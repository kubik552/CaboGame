using System.Net.Sockets;

namespace CaboGame.Net;

/// <summary>
/// Сторона гостя: подключается к хосту по адресу и порту,
/// дальше работает через общий <see cref="NetConnection"/>.
/// </summary>
public static class NetClient
{
    private const int ConnectTimeoutMs = 5000;

    /// <summary>
    /// Подключиться к столу. Бросает <see cref="TimeoutException"/> или
    /// <see cref="SocketException"/>, если хост недоступен.
    /// </summary>
    public static async Task<NetConnection> ConnectAsync(string host, int port)
    {
        var tcp = new TcpClient();
        Task connect = tcp.ConnectAsync(host, port);
        Task done = await Task.WhenAny(connect, Task.Delay(ConnectTimeoutMs)).ConfigureAwait(false);
        if (done != connect)
        {
            tcp.Dispose();
            throw new TimeoutException($"Хост {host}:{port} не отвечает.");
        }
        await connect.ConfigureAwait(false);
        return new NetConnection(tcp);
    }
}
