using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CaboGame.Models;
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
        /// <summary>Места за столом: [0] — хост, дальше гости/боты; "" — свободно.</summary>
        private string[] _seats = Array.Empty<string>();
        /// <summary>Сложность бота на месте (только у хоста): null — место не занято ботом.</summary>
        private BotDifficulty?[] _botDifficulty = Array.Empty<BotDifficulty?>();
        /// <summary>У гостя: какие места в составе хоста заняты ботами (из Welcome).</summary>
        private bool[] _botFlags = Array.Empty<bool>();
        private string _hostName = "Хост";
        /// <summary>Место → соединение гостя (только у хоста).</summary>
        private readonly Dictionary<int, NetConnection> _guests = new();
        /// <summary>Своё место (гость), назначено в Welcome.</summary>
        private int _mySeat = -1;
        /// <summary>Имена, пришедшие от хоста (по местам).</summary>
        private string[] _names = Array.Empty<string>();

        // Кисти строк состава (тёмная тема лобби)
        private static readonly Brush SlotNameBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0xDC, 0xDC));
        private static readonly Brush SlotMutedBrush = new SolidColorBrush(Color.FromRgb(0x7A, 0x7A, 0x7A));
        private static readonly Brush SlotSubBrush = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));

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
            _botDifficulty = new BotDifficulty?[_capacity];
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
                int seat = Array.FindIndex(_seats, s => string.IsNullOrWhiteSpace(s));
                if (seat < 0)
                {
                    // Досылаем отказ и рвём соединение (иначе гость висит в ожидании).
                    _ = conn.SendAsync(Packet.Error("Стол полон — за столом уже максимум игроков."))
                           .ContinueWith(_ => conn.Close());
                    return;
                }

                conn.Seat = seat;                           // первое свободное место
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

                // Пересобираем состав подряд: хост, затем остальные гости и боты в прежнем порядке.
                var oldGuests = new Dictionary<int, NetConnection>(_guests);
                var newGuests = new Dictionary<int, NetConnection>();
                var newSeats = new string[_capacity];
                var newBots = new BotDifficulty?[_capacity];
                newSeats[0] = _seats.Length > 0 ? _seats[0] : _hostName;

                int pos = 1;
                for (int old = 1; old < _capacity; old++)
                {
                    if (oldGuests.TryGetValue(old, out var gc) && !ReferenceEquals(gc, conn))
                    {
                        gc.Seat = pos;
                        newGuests[pos] = gc;
                        newSeats[pos] = gc.PlayerName;
                        pos++;
                    }
                    else if (old < _botDifficulty.Length && _botDifficulty[old] is BotDifficulty bd)
                    {
                        newSeats[pos] = _seats[old];
                        newBots[pos] = bd;
                        pos++;
                    }
                }

                _guests.Clear();
                foreach (var kv in newGuests) _guests[kv.Key] = kv.Value;
                _seats = newSeats;
                _botDifficulty = newBots;

                RefreshLobby();
                SendSeats();
            });
        }

        /// <summary>Отправить всем гостям актуальный состав и их места.</summary>
        private void SendSeats()
        {
            var bots = new bool[_capacity];
            for (int i = 0; i < _capacity; i++)
                bots[i] = i < _botDifficulty.Length && _botDifficulty[i] != null;

            foreach (var kv in _guests)
            {
                int seat = kv.Key;
                _ = kv.Value.SendAsync(Packet.For(PacketKind.Welcome,
                    new WelcomeMsg { Seat = seat, Names = _seats, Bots = bots }));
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
                    _botFlags = w.Bots ?? Array.Empty<bool>();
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

                    // Место в укомплектованном составе прислал хост (свободные места сжаты).
                    int seat = sg?.Seat ?? -1;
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

            // Укомплектовываем состав: только занятые места, подряд (свободные пропускаем).
            var present = new List<(string Name, BotDifficulty? Bot, NetConnection? Guest)>();
            for (int i = 0; i < _capacity; i++)
            {
                if (string.IsNullOrWhiteSpace(_seats[i])) continue;
                NetConnection? guest = _guests.TryGetValue(i, out var gc) ? gc : null;
                BotDifficulty? bot = guest == null && i > 0 ? _botDifficulty[i] : null;
                present.Add((_seats[i], bot, guest));
            }
            if (present.Count < 2) return;

            string[] names = present.Select(p => p.Name).ToArray();
            BotDifficulty?[] bots = present.Select(p => p.Bot).ToArray();

            StartButton.IsEnabled = false;
            var peers = new List<NetConnection>();
            for (int newSeat = 0; newSeat < present.Count; newSeat++)
            {
                var conn = present[newSeat].Guest;
                if (conn == null) continue;
                conn.Seat = newSeat;
                peers.Add(conn);
                await conn.SendAsync(Packet.For(PacketKind.StartGame,
                    new StartGameMsg { Names = names, Seat = newSeat }));
            }

            _handedOff = true;
            LobbyTitle.Text = "ПАРТИЯ НАЧИНАЕТСЯ";
            LobbySubtitle.Text = "Стол готов — открывается игровой стол…";
            Application.Current.MainWindow?.Hide();   // главное меню убираем — игрок уходит за стол
            _game = new GameWindow(peers, names, bots);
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

        /// <summary>Список мест по данным хоста: занято/свободно, боты, своё место помечено.</summary>
        private void RefreshLobby()
        {
            CapacityLabel.Text = $"мест за столом: {_capacity}";
            BuildHostSlots();
            StartButton.IsEnabled = Occupied >= 2;
            LobbySubtitle.Text = Occupied >= 2
                ? $"За столом {Occupied} из {_capacity} — можно начинать партию."
                : "Ожидание игроков — подключитесь по адресу ниже или добавьте бота.";
        }

        /// <summary>Список мест у гостя: пришёл состав по местам от хоста.</summary>
        private void RefreshGuestLobby()
        {
            CapacityLabel.Text = $"мест за столом: {_names.Length}";
            BuildGuestSlots();
        }

        // ======================= Слоты и боты (хост) =======================

        /// <summary>Строки мест у хоста: у свободного места — «+» и выбор сложности, у бота — «×» и сложность.</summary>
        private void BuildHostSlots()
        {
            SlotsPanel.Children.Clear();

            for (int i = 0; i < _capacity; i++)
            {
                int seat = i; // копия для лямбд
                string name = _seats[i];
                bool free = string.IsNullOrWhiteSpace(name);
                bool isBot = !free && _botDifficulty[i] != null;

                var row = new StackPanel { Margin = new Thickness(0, i == 0 ? 0 : 5, 0, 0) };

                var line = new Grid();
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                string text = free
                    ? $"{i + 1}.  —  свободно"
                    : i == 0
                        ? $"{i + 1}.  {name}   (хост, вы)"
                        : isBot
                            ? $"{i + 1}.  {name}   (бот)"
                            : $"{i + 1}.  {name}   (гость)";

                line.Children.Add(new TextBlock
                {
                    Text = text,
                    FontSize = 15,
                    Foreground = free ? SlotMutedBrush : SlotNameBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });

                if (free)
                {
                    var combo = MakeDifficultyCombo(BotDifficulty.Medium, null);
                    var add = new Button
                    {
                        Content = "+",
                        Style = (Style)FindResource("SlotBtn"),
                        Margin = new Thickness(8, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    System.Windows.Automation.AutomationProperties.SetName(add, "добавить бота");
                    System.Windows.Automation.AutomationProperties.SetHelpText(add, $"место {seat + 1}");
                    add.Click += (_, _) =>
                        AddBot(seat, (BotDifficulty)Math.Clamp(combo.SelectedIndex, 0, 2));
                    Grid.SetColumn(add, 1);
                    line.Children.Add(add);
                    row.Children.Add(line);
                    row.Children.Add(MakeDifficultyRow(combo, $"Сложность бота на месте {seat + 1}"));
                }
                else if (isBot)
                {
                    var combo = MakeDifficultyCombo(_botDifficulty[i]!.Value,
                        d => { _botDifficulty[seat] = d; });
                    var remove = new Button
                    {
                        Content = "×",
                        Style = (Style)FindResource("SlotBtn"),
                        Margin = new Thickness(8, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    System.Windows.Automation.AutomationProperties.SetName(remove, "убрать бота");
                    System.Windows.Automation.AutomationProperties.SetHelpText(remove, $"место {seat + 1}");
                    remove.Click += (_, _) => RemoveBot(seat);
                    Grid.SetColumn(remove, 1);
                    line.Children.Add(remove);
                    row.Children.Add(line);
                    row.Children.Add(MakeDifficultyRow(combo, $"Сложность бота на месте {seat + 1}"));
                }
                else
                {
                    row.Children.Add(line);
                }

                SlotsPanel.Children.Add(row);
            }
        }

        private void BuildGuestSlots()
        {
            SlotsPanel.Children.Clear();

            for (int i = 0; i < _names.Length; i++)
            {
                string name = _names[i];
                bool free = string.IsNullOrWhiteSpace(name);
                bool bot = !free && i < _botFlags.Length && _botFlags[i];

                string text = free
                    ? $"{i + 1}.  —  свободно"
                    : i == _mySeat
                        ? $"{i + 1}.  {name}   (ваше место)"
                        : i == 0
                            ? $"{i + 1}.  {name}   (хост)"
                            : bot
                                ? $"{i + 1}.  {name}   (бот)"
                                : $"{i + 1}.  {name}   (гость)";

                SlotsPanel.Children.Add(new TextBlock
                {
                    Text = text,
                    FontSize = 15,
                    Foreground = free ? SlotMutedBrush : SlotNameBrush,
                    Margin = new Thickness(0, i == 0 ? 0 : 5, 0, 0),
                });
            }
        }

        /// <summary>Выпадающий список сложности бота (тёмный, 3 пункта).</summary>
        private ComboBox MakeDifficultyCombo(BotDifficulty current, Action<BotDifficulty>? onChanged)
        {
            var combo = new ComboBox
            {
                Width = 108,
                Style = (Style)FindResource("DarkCombo"),
                ItemsSource = BotDifficultyInfo.Display,
                SelectedIndex = (int)current,
                VerticalAlignment = VerticalAlignment.Center,
            };
            System.Windows.Automation.AutomationProperties.SetName(combo, "сложность бота");

            if (onChanged != null)
            {
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedIndex is >= 0 and <= 2)
                        onChanged((BotDifficulty)combo.SelectedIndex);
                };
            }
            return combo;
        }

        private static StackPanel MakeDifficultyRow(ComboBox combo, string label)
        {
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(22, 2, 0, 1),
            };
            panel.Children.Add(new TextBlock
            {
                Text = "Сложность",
                FontSize = 12,
                Foreground = SlotSubBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            });
            panel.Children.Add(combo);
            return panel;
        }

        /// <summary>Хост добавил бота в свободное место (сложность берётся из списка под слотом).</summary>
        private void AddBot(int seat, BotDifficulty difficulty)
        {
            if (!_isHost || _game != null) return;
            if (seat < 0 || seat >= _capacity || !string.IsNullOrWhiteSpace(_seats[seat])) return;

            _seats[seat] = NextBotName();
            _botDifficulty[seat] = difficulty;
            RefreshLobby();
            SendSeats();
        }

        /// <summary>Хост убрал бота — место снова свободно.</summary>
        private void RemoveBot(int seat)
        {
            if (!_isHost || _game != null) return;
            if (seat <= 0 || seat >= _capacity || _botDifficulty[seat] == null) return;

            _seats[seat] = string.Empty;
            _botDifficulty[seat] = null;
            RefreshLobby();
            SendSeats();
        }

        private string NextBotName()
        {
            for (int k = 1; k <= 4; k++)
            {
                string candidate = $"Бот {k}";
                if (!_seats.Any(s => string.Equals(s, candidate, StringComparison.OrdinalIgnoreCase)))
                    return candidate;
            }
            return "Бот";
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
