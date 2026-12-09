using System.Net;
using System.Net.Sockets;

namespace CaboGame.Net;

/// <summary>
/// Сторона хоста: слушает порт, принимает подключения, ведёт список игроков.
/// Партию и правила хост ведёт сам — здесь только соединения.
/// </summary>
public sealed class NetHost : IDisposable
{
    public const int DefaultPort = 7777;

    private readonly TcpListener _listener;
    private readonly List<NetConnection> _connections = new();
    private readonly object _sync = new();
    private int _started;

    /// <summary>Игрок подключился и прислал корректный Hello (фоновый поток).</summary>
    public event Action<NetConnection>? PlayerJoined;

    /// <summary>Игрок отключился.</summary>
    public event Action<NetConnection>? PlayerLeft;

    /// <summary>Пакет от игрока (кроме Hello), назначенный для уровня игры.</summary>
    public event Action<NetConnection, Packet>? PacketReceived;

    public int Port { get; }

    public NetHost(int port = DefaultPort)
    {
        Port = port;
        _listener = new TcpListener(IPAddress.Any, port);
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    private async Task AcceptLoopAsync()
    {
        while (true)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch
            {
                return; // Слушатель закрыт.
            }

            var conn = new NetConnection(tcp);
            lock (_sync) _connections.Add(conn);
            conn.Closed += OnConnectionClosed;
            NetConnection connection = conn;
            connection.PacketReceived += packet => OnConnectionPacket(connection, packet);
        }
    }

    private void OnConnectionPacket(NetConnection conn, Packet packet)
    {
        if (packet.Kind == PacketKind.Hello)
        {
            HelloMsg? hello = packet.Payload<HelloMsg>();
            if (hello == null || hello.Version != Packet.ProtocolVersion)
            {
                // Сначала дослать отказ, и только потом рвать соединение (иначе пакет теряется).
                _ = conn.SendAsync(Packet.Error("Версия протокола не совпадает — обновите клиента."))
                       .ContinueWith(_ => conn.Close());
                return;
            }

            if (conn.PlayerName.Length == 0)
            {
                conn.PlayerName = string.IsNullOrWhiteSpace(hello.Name) ? "Игрок" : hello.Name.Trim();
                PlayerJoined?.Invoke(conn);
            }
            return;
        }

        PacketReceived?.Invoke(conn, packet);
    }

    private void OnConnectionClosed(NetConnection conn)
    {
        lock (_sync) _connections.Remove(conn);
        PlayerLeft?.Invoke(conn);
    }

    /// <summary>Отправить пакет всем подключённым.</summary>
    public void Broadcast(Packet packet)
    {
        foreach (var conn in Connections)
            _ = conn.SendAsync(packet);
    }

    /// <summary>Все подключённые соединения (снимок).</summary>
    public List<NetConnection> Connections
    {
        get { lock (_sync) return new List<NetConnection>(_connections); }
    }

    /// <summary>Перестать принимать новые подключения, не разрывая уже открытые.</summary>
    public void StopListening()
    {
        try { _listener.Stop(); } catch { /* уже остановлен */ }
    }

    public void Dispose()
    {
        StopListening();
        foreach (var conn in Connections) conn.Dispose();
    }
}
