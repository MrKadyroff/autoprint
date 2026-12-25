using System.IO;
using System.Net.Sockets;

namespace AutoPrint.Services;

/// <summary>
/// Прямая печать на сетевой термопринтер по протоколу RAW / JetDirect (TCP 9100).
/// Для принтеров, подключённых по RJ45, драйвер Windows не нужен — ESC/POS байты
/// уходят прямо в сокет.
/// </summary>
public static class RawNetworkPrinter
{
    public const int DefaultPort = 9100;

    /// <summary>Проверка доступности endpoint: TCP-подключение с таймаутом.</summary>
    public static async Task<bool> ProbeAsync(string host, int port, int timeoutMs = 400)
    {
        var client = new TcpClient();
        try
        {
            var connect = client.ConnectAsync(host, port);
            var done = await Task.WhenAny(connect, Task.Delay(timeoutMs));
            if (done != connect)
            {
                // Таймаут: ConnectAsync ещё летит в фоне. Просто выбросить client из-под него
                // (через using) — значит оборвать соединение и получить необработанное исключение
                // на финализаторе (при массовом сканировании подсети — сотни таких в лог).
                // Поэтому наблюдаем и гасим исход отдельно, диспозим только когда он реально завершится.
                _ = connect.ContinueWith(t => { _ = t.Exception; client.Dispose(); },
                    TaskScheduler.Default);
                return false;
            }
            await connect;                          // пробросить исключение, если было
            bool ok = client.Connected;
            client.Dispose();
            return ok;
        }
        catch
        {
            client.Dispose();
            return false;
        }
    }

    /// <summary>
    /// Мягкая проверка "это похоже на ESC/POS-принтер": шлём запрос реального статуса
    /// (DLE EOT 1) и ждём хоть один байт ответа. Порт 9100 открыт не только у чековых
    /// принтеров (JetDirect есть и у обычных офисных МФУ) — так отличаем чужое устройство.
    /// Best-effort: не все модели/прошивки отвечают на статус даже будучи ESC/POS, поэтому
    /// используется только как подсказка в диагностике, а не жёсткий фильтр.
    /// </summary>
    public static async Task<bool> LooksLikeEscPosAsync(string host, int port, int timeoutMs = 400)
    {
        var client = new TcpClient();
        try
        {
            var connect = client.ConnectAsync(host, port);
            if (await Task.WhenAny(connect, Task.Delay(timeoutMs)) != connect)
            {
                // Как и в ProbeAsync: не диспозим синхронно, пока connect ещё летит —
                // это оборвёт его и даст необработанное исключение на финализаторе.
                _ = connect.ContinueWith(t => { _ = t.Exception; client.Dispose(); }, TaskScheduler.Default);
                return false;
            }
            await connect;

            var stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 0x10, 0x04, 0x01 });   // DLE EOT 1 — запрос статуса принтера

            var buffer = new byte[1];
            var read = stream.ReadAsync(buffer).AsTask();
            if (await Task.WhenAny(read, Task.Delay(timeoutMs)) != read)
            {
                // Тот же приём: чтение может ещё выполняться — гасим исход в фоне, а не рвём сокет сейчас.
                _ = read.ContinueWith(t => { _ = t.Exception; client.Dispose(); }, TaskScheduler.Default);
                return false;
            }
            client.Dispose();
            return await read > 0;
        }
        catch
        {
            client.Dispose();
            return false;
        }
    }

    /// <summary>Размер порции записи в сокет и пауза между порциями.</summary>
    private const int ChunkSize = 4096;
    private const int ChunkPauseMs = 10;

    /// <summary>
    /// Отправляет байты на сетевой принтер (открыть сокет → записать → закрыть).
    /// Пишет порциями с короткой паузой, чтобы не заливать дешёвый принтер одним залпом,
    /// и проверяет отмену между порциями. Ошибка после начала записи бросается как
    /// <see cref="PrinterSendInterruptedException"/> — принтер уже получил часть чека.
    /// </summary>
    public static async Task SendBytesAsync(string host, int port, byte[] bytes, int timeoutMs = 5000,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var client = new TcpClient();
        var connect = client.ConnectAsync(host, port);
        if (await Task.WhenAny(connect, Task.Delay(timeoutMs)) != connect)
        {
            // Не диспозим client синхронно (это оборвёт ещё летящий connect и даст
            // необработанное исключение на финализаторе) — гасим исход в фоне.
            _ = connect.ContinueWith(t => { _ = t.Exception; client.Dispose(); }, TaskScheduler.Default);
            throw new PrinterNotReadyException($"Принтер {host}:{port} недоступен: нет ответа за {timeoutMs} мс.");
        }

        try
        {
            try { await connect; }
            catch (SocketException ex)
            {
                throw new PrinterNotReadyException($"Принтер {host}:{port} недоступен: {ex.Message}", ex);
            }
            await using var stream = client.GetStream();
            int sent = 0;
            try
            {
                while (sent < bytes.Length)
                {
                    int n = Math.Min(ChunkSize, bytes.Length - sent);
                    await stream.WriteAsync(bytes.AsMemory(sent, n), ct);
                    sent += n;
                    if (sent < bytes.Length) await Task.Delay(ChunkPauseMs, ct);
                }
                await stream.FlushAsync(ct);
                // Корректное закрытие: принтер получает FIN после всех данных, а не RST.
                client.Client.Shutdown(SocketShutdown.Send);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new PrinterSendInterruptedException(
                    $"Связь с {host}:{port} оборвалась во время печати (передано {sent} из {bytes.Length} байт): {ex.Message}", ex);
            }
        }
        finally
        {
            client.Dispose();
        }
    }
}

/// <summary>
/// Принтер не готов, и на него не ушло ни байта (выключен, нет бумаги, нет связи).
/// Очередь ждёт готовности и не расходует попытки: чек напечатается, когда принтер вернётся.
/// </summary>
public class PrinterNotReadyException : IOException
{
    public PrinterNotReadyException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Передача чека оборвалась посередине: принтер уже получил часть данных.</summary>
public class PrinterSendInterruptedException : IOException
{
    public PrinterSendInterruptedException(string message, Exception inner) : base(message, inner) { }
}
