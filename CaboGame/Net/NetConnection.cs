using System.IO;
using System.Net.Sockets;

namespace CaboGame.Net;

/// <summary>
/// Двустороннее TCP-соединение: отправка конвертов с префиксом длины
/// и фоновый цикл приёма. Не знает ничего о правилах игры — только байты.
/// </summary>
public sealed class NetConnection : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _closed;

    /// <summary>Короткая пометка для журнала (удалённый адрес).</summary>
    public string RemoteEndPoint { get; }

    /// <summary>Имя игрока, заполненное после Hello.</summary>
    public string PlayerName { get; set; } = string.Empty;

    /// <summary>Место за столом (0/1), назначается хостом.</summary>
    public int Seat { get; set; } = -1;

    public bool IsClosed => _closed != 0;

    /// <summary>Пришёл пакет (вызывается из фонового потока — мarshal в UI самому).
    /// Цикл приёма стартует только при первой подписке — пакеты, пришедшие раньше,
    /// не теряются (сокет ещё не читается).</summary>
    public event Action<Packet>? PacketReceived
    {
        add { _packetReceived += value; StartReceive(); }
        remove { _packetReceived -= value; }
    }

    /// <summary>Соединение закрылось (обрыв или выход). Если уже закрыто — сработает сразу.</summary>
    public event Action<NetConnection>? Closed
    {
        add { _closedHandlers += value; if (IsClosed) value?.Invoke(this); }
        remove { _closedHandlers -= value; }
    }

    private Action<Packet>? _packetReceived;
    private Action<NetConnection>? _closedHandlers;
    private int _receiveStarted;

    public NetConnection(TcpClient tcp)
    {
        _tcp = tcp;
        _tcp.NoDelay = true;
        _stream = tcp.GetStream();
        RemoteEndPoint = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
        // Цикл приёма запускается при первой подписке на PacketReceived (см. StartReceive).
    }

    private void StartReceive()
    {
        if (Interlocked.Exchange(ref _receiveStarted, 1) != 0) return;
        _ = ReceiveLoopAsync();
    }

    /// <summary>Отправить пакет. Потокобезопасно.</summary>
    public async Task SendAsync(Packet packet)
    {
        if (IsClosed) return;
        byte[] frame = NetFrame.Encode(packet);
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(frame).ConfigureAwait(false);
        }
        catch
        {
            Close();
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Фоновый цикл чтения: разбирает конверты, пока соединение живо.</summary>
    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (!IsClosed)
            {
                Packet? packet = await NetFrame.ReadAsync(_stream).ConfigureAwait(false);
                if (packet == null) break;
                _packetReceived?.Invoke(packet);
            }
        }
        catch
        {
            // Обрыв связи — нормальный исход, обработается ниже.
        }
        finally
        {
            Close();
        }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try { _tcp.Close(); } catch { /* уже закрыто */ }
        _closedHandlers?.Invoke(this);
    }

    public void Dispose() => Close();
}

/// <summary>Фрейминг: [4 байта длины][UTF-8 JSON конверта].</summary>
public static class NetFrame
{
    public static byte[] Encode(Packet packet)
    {
        byte[] body = System.Text.Encoding.UTF8.GetBytes(packet.Json);
        // Заголовок: длина тела + 1 байт на тип пакета (<= 1 МБ, помещается в 4 байта).
        var buf = new byte[4 + 1 + body.Length];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), body.Length);
        buf[4] = (byte)packet.Kind;
        body.CopyTo(buf.AsSpan(5));
        return buf;
    }

    public static async Task<Packet?> ReadAsync(Stream stream)
    {
        byte[]? header = await ReadExactAsync(stream, 4).ConfigureAwait(false);
        if (header == null) return null;
        int length = BitConverter.ToInt32(header, 0);
        if (length < 0 || length > Packet.MaxPayloadSize) return null;

        byte[]? rest = await ReadExactAsync(stream, 1 + length).ConfigureAwait(false);
        if (rest == null) return null;

        return new Packet
        {
            Kind = (PacketKind)rest[0],
            Json = System.Text.Encoding.UTF8.GetString(rest, 1, length),
        };
    }

    /// <summary>Ровно count байт из потока; null — конец потока или обрыв.</summary>
    private static async Task<byte[]?> ReadExactAsync(Stream stream, int count)
    {
        var buffer = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset)).ConfigureAwait(false);
            if (read <= 0) return null;
            offset += read;
        }
        return buffer;
    }
}
