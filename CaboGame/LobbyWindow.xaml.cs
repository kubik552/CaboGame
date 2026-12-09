using System.Net;
using System.Net.Sockets;
using System.Windows;
using CaboGame.Net;

namespace CaboGame
{
    /// <summary>
    /// Лобби сетевой игры на 2–4 игрока: выбор вместимости (хост), подключение гостей,
    /// список занятых мест, запуск партии. Транспорт — CaboGame.Net (TCP, протокол с версией).
    /// </summary>
    public partial class LobbyWindow : Window
    {
        private NetHost? _host;
        private NetConnection? _toHost;      // гость: соединение с хостом
        private bool _isHost;
        private bool _handedOff;
        private GameWindow? _game;

        /// <summary>Вместимость стола (2–4), выбирается хостом до создания стола.</summary>
        private int _capacity = 4;
        /// <summary>Места за столом: [0] — хост, дальше гости; "" — свободно (без дыр).</summary>
        private string[] _seats = Array.Empty<string>();
        private string _hostName = "Хост";
        /// <summary>Место → соединение гостя (только у хоста).</summary>
        private readonly Dictionary<int, NetConnection> _guests = new();
        /// <summary>Своё место (гость), назначено в Welcome.</summary>
        private int _mySeat = -1;
        /// <summary>Имена, пришедшие от хоста (по местам).</summary>
        private string[] _names = Array.Empty<string>();

        public LobbyWindow()
        {
            InitializeComponent();
            AddressHint.Text = "Хост: адрес узнаете после создания стола. " +
                               "Гость: введите адрес ПК хоста.";
        }

        // ======================= Выбор вместимости =======================

        private void Capacity_Changed(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement el) return;

            // Пока стол не создан, число мест можно менять; после — выбор уже не важен.
            switch (el.Name)
            {
                case "Cap2": _capacity = 2; break;
                case "Cap3": _capacity = 3; break;
                case "Cap4": _capacity = 4; break;
                default: return;
            }

            // Кнопки вместимости исключают друг друга (радиогруппа вручную).
            if (Cap2 != null && Cap2.IsChecked == true && el.Name != "Cap2") Cap2.IsChecked = false;
            if (Cap3 != null && Cap3.IsChecked == true && el.Name != "Cap3") Cap3.IsChecked = false;
            if (Cap4 != null && Cap4.IsChecked == true && el.Name != "Cap4") Cap4.IsChecked = false;
        }

        // ======================= Роль: хост =======================

        private void Host_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetPort(out int port)) return;
            _hostName = string.IsNullOrWhiteSpace(NameBox.Text) ? "Хост" : NameBox.Text.Trim();

            try
            {
                _host = new NetHost(port);
                _host.Start();
            }
            catch (SocketException ex)
            {
                RoleStatus.Text = $"Не удалось открыть порт {port}: {ex.Message}";
                return;
            }

            _isHost = true;
            Title = "Cabo — хост: ожидание игроков";
            _seats = new string[_capacity];
            _seats[0] = _hostName;
            _host.PlayerJoined += OnGuestJoined;
            _host.PlayerLeft += OnGuestLeft;

            ShowLobby();
            LobbyTitle.Text = "СТОЛ СОЗДАН";
            AddressLabel.Text = $"Адрес для подключения  (порт {port}):";
            AddressValue.Text = LocalAddresses();
            RefreshLobby();
        }

        /// <summary>Игрок подключился и прислал Hello (фоновый поток).</summary>
        private void OnGuestJoined(NetConnection conn)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_game != null) return;                 // партия уже идёт
                if (Occupied >= _capacity)
                {
                    // Досылаем отказ и рвём соединение (иначе гость висит в ожидании).
                    _ = conn.SendAsync(Packet.Error("Стол полон — за столом уже максимум игроков."))
                           .ContinueWith(_ => conn.Close());
                    return;
                }

                int seat = Occupied;                        // места заняты подряд, без дыр
                conn.Seat = seat;
                _guests[seat] = conn;
                _seats[seat] = conn.PlayerName;
                RefreshLobby();
                SendSeats();
            });
        }

        /// <summary>Игрок отключился — освобождаем место и пересобираем состав.</summary>
        private void OnGuestLeft(NetConnection conn)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_game != null) return;

                var rest = _guests
                    .Where(kv => !ReferenceEquals(kv.Value, conn))
                    .OrderBy(kv => kv.Key)
                    .Select(kv => kv.Value)
                    .ToList();

                _guests.Clear();
                _seats = new string[_capacity];
                _seats[0] = _hostName;
                for (int i = 0; i < rest.Count; i++)
                {
                    rest[i].Seat = i + 1;
                    _guests[i + 1] = rest[i];
                    _seats[i + 1] = rest[i].PlayerName;
                }

                RefreshLobby();
                SendSeats();
            });
        }

        /// <summary>Отправить всем гостям актуальный состав и их места.</summary>
        private void SendSeats()
        {
            foreach (var kv in _guests)
            {
                int seat = kv.Key;
                _ = kv.Value.SendAsync(Packet.For(PacketKind.Welcome,
                    new WelcomeMsg { Seat = seat, Names = _seats }));
            }
        }

        private int Occupied => _seats.Count(s => !string.IsNullOrWhiteSpace(s));

        // ======================= Роль: гость =======================

        private async void Join_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetPort(out int port)) return;
            string address = AddressBox.Text.Trim();
            string name = string.IsNullOrWhiteSpace(NameBox.Text) ? "Гость" : NameBox.Text.Trim();

            JoinButton.IsEnabled = false;
            HostButton.IsEnabled = false;
            RoleStatus.Foreground = System.Windows.Media.Brushes.Gray;
            RoleStatus.Text = "Подключение…";

            try
            {
                _toHost = await NetClient.ConnectAsync(address, port);
            }
            catch (Exception ex)
            {
                RoleStatus.Foreground = System.Windows.Media.Brushes.IndianRed;
                RoleStatus.Text = $"Не удалось подключиться: {ex.Message}";
                JoinButton.IsEnabled = true;
                HostButton.IsEnabled = true;
                return;
            }

            _isHost = false;
            Title = "Cabo — гость: подключение";
            _toHost.PacketReceived += OnPacketFromHost;
            _toHost.Closed += OnLinkClosed;
            await _toHost.SendAsync(Packet.For(PacketKind.Hello, new HelloMsg { Name = name }));

            ShowLobby();
            LobbyTitle.Text = "ПОДКЛЮЧЕНИЕ";
            LobbySubtitle.Text = "Ждём, пока хост примет вас за стол…";
            AddressLabel.Text = "Хост:";
            AddressValue.Text = $"{address}:{port}";
        }

        private void OnPacketFromHost(Packet packet)
        {
            switch (packet.Kind)
            {
                case PacketKind.Welcome:
                    WelcomeMsg? w = packet.Payload<WelcomeMsg>();
                    if (w == null) return;
                    _names = w.Names;
                    _mySeat = w.Seat;
                    Dispatcher.BeginInvoke(() =>
                    {
                        LobbyTitle.Text = "ВЫ ЗА СТОЛОМ";
                        LobbySubtitle.Text = "Ждём, когда хост запустит партию…";
                        RefreshGuestLobby();
                    });
                    break;

                case PacketKind.StartGame:
                    StartGameMsg? sg = packet.Payload<StartGameMsg>();
                    string[] names = (sg?.Names ?? Array.Empty<string>())
                        .Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
                    if (names.Length is < 2 or > 4)
                        names = _names.Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();

                    int seat = _mySeat;
                    if (seat < 0 || seat >= names.Length)
                    {
                        string mine = _mySeat >= 0 && _mySeat < _names.Length ? _names[_mySeat] : "";
                        seat = Math.Max(0, Array.IndexOf(names, mine));
                    }

                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_game != null) return;
                        LobbyTitle.Text = "ПАРТИЯ НАЧИНАЕТСЯ";
                        LobbySubtitle.Text = "Стол готов — открывается игровой стол…";
                        OpenGuestGame(names, seat);
                    });
                    break;

                case PacketKind.Error:
                    ErrorMsg? err = packet.Payload<ErrorMsg>();
                    Dispatcher.BeginInvoke(() =>
                    {
                        RoleStatus.Foreground = System.Windows.Media.Brushes.IndianRed;
                        RoleStatus.Text = err?.Text ?? "Хост отклонил подключение.";
                        JoinButton.IsEnabled = true;
                        HostButton.IsEnabled = true;
                    });
                    break;
            }
        }

        private void OnLinkClosed(NetConnection conn)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (LobbyView.Visibility != Visibility.Visible || _game != null) return;
                LobbyTitle.Text = "СВЯЗЬ ПОТЕРЯНА";
                LobbySubtitle.Text = "Хост закрыл стол или пропала сеть.";
            });
        }

        // ======================= Запуск партии =======================

        private async void Start_Click(object sender, RoutedEventArgs e)
        {
            if (!_isHost || _game != null) return;
            string[] names = _seats.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            if (names.Length < 2) return;

            StartButton.IsEnabled = false;
            var peers = _guests.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
            foreach (var conn in peers)
                await conn.SendAsync(Packet.For(PacketKind.StartGame, new StartGameMsg { Names = names }));

            _handedOff = true;
            LobbyTitle.Text = "ПАРТИЯ НАЧИНАЕТСЯ";
            LobbySubtitle.Text = "Стол готов — открывается игровой стол…";
            Application.Current.MainWindow?.Hide();   // главное меню убираем — игрок уходит за стол
            _game = new GameWindow(peers, names);
            _game.Show();
            Close();
        }

        /// <summary>Гость: открыть свой экран стола и передать ему соединение.</summary>
        private void OpenGuestGame(string[] names, int localSeat)
        {
            if (_game != null || _toHost == null) return;
            _handedOff = true;
            Application.Current.MainWindow?.Hide();   // главное меню убираем — игрок уходит за стол
            _game = new GameWindow(_toHost, names, localSeat);
            _game.Show();

            // Игровое окно само слушает соединение.
            _toHost.PacketReceived -= OnPacketFromHost;
            _toHost.Closed -= OnLinkClosed;
            Close();
        }

        // ======================= Отрисовка лобби =======================

        /// <summary>Список мест по данным хоста: занято/свободно, своё место помечено.</summary>
        private void RefreshLobby()
        {
            CapacityLabel.Text = $"мест за столом: {_capacity}";
            PlayerList.Text = string.Join("\n", SlotLines(_seats, _isHost ? 0 : -1));
            StartButton.IsEnabled = Occupied >= 2;
            LobbySubtitle.Text = Occupied >= 2
                ? $"За столом {Occupied} из {_capacity} — можно начинать партию."
                : "Ожидание игроков — подключитесь по адресу ниже.";
        }

        /// <summary>Список мест у гостя: пришёл состав по местам от хоста.</summary>
        private void RefreshGuestLobby()
        {
            CapacityLabel.Text = $"мест за столом: {_names.Length}";
            PlayerList.Text = string.Join("\n", SlotLines(_names, _mySeat));
        }

        private static IEnumerable<string> SlotLines(string[] seats, int mySeat)
        {
            for (int i = 0; i < seats.Length; i++)
            {
                string n = seats[i];
                string slot = $"{i + 1}.";
                if (string.IsNullOrWhiteSpace(n))
                    yield return $"{slot}  —  свободно";
                else if (i == mySeat)
                    yield return $"{slot}  {n}   (ваше место)";
                else if (i == 0)
                    yield return $"{slot}  {n}   (хост)";
                else
                    yield return $"{slot}  {n}   (гость)";
            }
        }

        private void ShowLobby()
        {
            RoleView.Visibility = Visibility.Collapsed;
            LobbyView.Visibility = Visibility.Visible;
            // Стартовать партию может только хост — гостю кнопка не показывается.
            StartButton.Visibility = _isHost ? Visibility.Visible : Visibility.Collapsed;
        }

        // ======================= Служебное =======================

        private bool TryGetPort(out int port)
        {
            if (int.TryParse(PortBox.Text.Trim(), out port) && port is > 0 and <= 65535)
            {
                RoleStatus.Text = string.Empty;
                return true;
            }
            RoleStatus.Text = "Порт должен быть числом от 1 до 65535.";
            return false;
        }

        private void PortBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            PortBox.BorderBrush = new System.Windows.Media.BrushConverter()
                .ConvertFromString(int.TryParse(PortBox.Text.Trim(), out int p) && p is >= 1 and <= 65535
                    ? "#3D3D3D" : "#C85A5A") as System.Windows.Media.Brush ?? PortBox.BorderBrush;
        }

        /// <summary>Локальные IPv4 для показа хосту (домашняя сеть в приоритете).</summary>
        private static string LocalAddresses()
        {
            try
            {
                var all = Dns.GetHostAddresses(Dns.GetHostName())
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Where(a => !IPAddress.IsLoopback(a))
                    .Select(a => a.ToString())
                    .ToList();
                var ordered = all
                    .OrderByDescending(a => a.StartsWith("192.168."))
                    .ThenByDescending(a => a.StartsWith("10."))
                    .ToList();
                return string.Join("   ·   ", ordered);
            }
            catch
            {
                return " (не удалось определить адрес)";
            }
        }

        private void Back_Click(object sender, RoutedEventArgs e) => Close();

        private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_handedOff)
            {
                // Соединения принадлежат игровому окну — здесь только новые подключения.
                _host?.StopListening();
                return;
            }
            try { _toHost?.SendAsync(Packet.For(PacketKind.Leave, new { })).Wait(200); } catch { /* закрываемся */ }
            _toHost?.Dispose();
            _host?.Dispose();
        }
    }
}
