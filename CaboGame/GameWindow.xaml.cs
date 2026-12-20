using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CaboGame.Models;
using CaboGame.Net;

namespace CaboGame
{
    /// <summary>
    /// Игровой стол сетевой партии на 2-4 игрока.
    /// Гость держит одно соединение с хостом; хост ведёт авторитетный движок
    /// и рассылает каждому игроку состояние, замаскированное под его место.
    /// </summary>
    public partial class GameWindow : Window
    {
        private readonly GameEngine _engine;
        private string _uiMessage = string.Empty;
        private bool _showKnown = true;
        private bool _noticeActive;
        private bool _terminalNotice;   // финальное уведомление (уход/обрыв) - его нельзя перетирать
        private bool _discardHovered;
        private bool _deckHovered;
        private DispatcherTimer? _revealTimer;

        // ======== Сетевая партия ========
        /// <summary>Связь гостя с хостом (null - мы хост).</summary>
        private readonly NetConnection? _link;
        /// <summary>Авторитетный движок (только у хоста; у гостя null).</summary>
        private readonly GameEngine? _real;
        /// <summary>Место игрока за этим экраном (0 - хост, 1..3 - гости).</summary>
        private readonly int _localSeat;
        /// <summary>У хоста: место → соединение гостя.</summary>
        private readonly Dictionary<int, NetConnection> _peers = new();
        private bool _netLeaving;
        /// <summary>Последнее отправленное/применённое действие (для подписи показа карты).</summary>
        private string _lastKind = string.Empty;
        /// <summary>Уведомление «обмен не уже» показано - чтобы не показывать повторно.</summary>
        private bool _matchNoticeShown;
        /// <summary>Стол получен от хоста (до этого клики не отправляются).</summary>
        private bool _stateArrived;

        // ======== Боты (только на хосте) ========
        /// <summary>Сложность бота по месту; null - живой игрок или пустое место.</summary>
        private readonly BotDifficulty?[] _botDifficulty = Array.Empty<BotDifficulty?>();
        /// <summary>Таймер следующего шага бота - боты ходят с заметной паузой.</summary>
        private DispatcherTimer? _botTimer;
        /// <summary>Пауза перед шагом бота, мс.</summary>
        private const int BotStepDelayMs = 700;

        // ======== Ряды игроков (создаются кодом по числу мест) ========
        private sealed class SeatPanel
        {
            public StackPanel Root { get; init; } = new();
            public TextBlock Label { get; init; } = new();
            public StackPanel Cards { get; init; } = new();
            /// <summary>Боковое место: карты лежат повёрнутыми к центру стола.</summary>
            public bool Side { get; set; }
        }

        private SeatPanel[] _seats = Array.Empty<SeatPanel>();

        private static readonly Dictionary<string, ImageSource> ImageCache = new();
        private static readonly SolidColorBrush HighlightBrush = new(Color.FromRgb(0xE8, 0xE8, 0xE8));
        private static readonly SolidColorBrush SelectedBrush = new(Color.FromRgb(0x9A, 0x9A, 0x9A));
        private static readonly SolidColorBrush CardEdge = new(Color.FromRgb(0x3A, 0x3A, 0x3A));
        private static readonly SolidColorBrush NameBrush = new(Color.FromRgb(0x7E, 0x7E, 0x7E));
        private static readonly SolidColorBrush OwnNameBrush = new(Color.FromRgb(0xC8, 0xC8, 0xC8));

        /// <summary>Размер карт за столом (у каждого игрока свой край) - подгоняется под высоту окна.</summary>
        private double SideCardW = 96;
        private double SideCardH = 135;

        /// <summary>Высота окна, занятая не-столом: поля, шапка, панель действий.</summary>
        private const double WindowChrome = 176;

        /// <summary>Гость: одно соединение с хостом и своё место за столом.</summary>
        public GameWindow(NetConnection link, string[] names, int localSeat)
        {
            InitializeComponent();
            _link = link;
            _localSeat = localSeat;
            _engine = new GameEngine(names);
            Title = "Cabo - сетевая партия (гость)";

            _link.PacketReceived += OnNetPacket;
            _link.Closed += OnNetClosed;

            BuildSeats();
            // Просим стартовое состояние - могло прийти раньше, чем мы подписались,
            // и один запрос мог потеряться: повторяем, пока стол не пришёл.
            var ping = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            ping.Tick += (_, _) =>
            {
                if (_stateArrived || _link == null || _link.IsClosed) { ping.Stop(); return; }
                _ = _link.SendAsync(Packet.For(PacketKind.Ping, new { }));
            };
            ping.Start();
            Render();
        }

        /// <summary>Хост: авторитетный движок и все соединения гостей (места уже присвоены).</summary>
        public GameWindow(IReadOnlyList<NetConnection> peers, string[] names, BotDifficulty?[]? bots = null)
        {
            InitializeComponent();
            _localSeat = 0;
            _botDifficulty = new BotDifficulty?[names.Length];
            if (bots != null)
                for (int i = 0; i < bots.Length && i < _botDifficulty.Length; i++)
                    _botDifficulty[i] = bots[i];
            _real = new GameEngine(names);
            _engine = new GameEngine(names);
            _engine.ImportState(_real.Export(0));
            _stateArrived = true; // у хоста стол есть с самого начала
            Title = "Cabo - сетевая партия (хост)";

            foreach (var peer in peers)
            {
                _peers[peer.Seat] = peer;
                var conn = peer;
                conn.PacketReceived += packet => OnPeerPacket(conn, packet);
                conn.Closed += OnNetClosed;
            }

            BuildSeats();
            PushState();
            Render();
        }

        // ======================= Сетевая маршрутизация =======================

        /// <summary>
        /// Единственная точка входа действий игрока.
        /// Хост - применить к авторитету и разослать; гость - отправить хосту.
        /// </summary>
        private void Act(string kind, int index = -1, bool flag = false, int target = -1)
        {
            if (!_stateArrived) return; // гость ещё без стола от хоста
            var action = new PlayerAction { K = kind, I = index, F = flag, T = target };
            _lastKind = kind;
            if (kind != PlayerAction.Kinds.SetConfirm) _matchNoticeShown = false;

            if (_real != null)
            {
                try
                {
                    _real.Apply(action, _localSeat);
                    _uiMessage = string.Empty;
                    PushState();
                }
                catch (InvalidOperationException ex)
                {
                    _uiMessage = "⚠ " + ex.Message;
                }
                Render();
                return;
            }

            // Гость: отправил - стол придёт StateMsg от хоста.
            _ = _link!.SendAsync(Packet.For(PacketKind.Action,
                new ActionMsg { Seat = _localSeat, D = JsonSerializer.Serialize(action, Packet.JsonOptions) }));
        }

        /// <summary>Хост: отправить каждому игроку маскированное состояние и обновить свой теневой стол.</summary>
        private void PushState()
        {
            if (_real == null) return;

            foreach (var kv in _peers)
            {
                int seat = kv.Key;
                string json = JsonSerializer.Serialize(_real.Export(seat), Packet.JsonOptions);
                _ = kv.Value.SendAsync(Packet.For(PacketKind.State, new StateMsg { ForSeat = seat, State = json }));
            }

            _engine.ImportState(_real.Export(_localSeat));
        }

        /// <summary>Хост: состояние только одному игроку (ответ на запрос живости).</summary>
        private void PushStateTo(NetConnection conn)
        {
            if (_real == null || conn.Seat < 0) return;
            string json = JsonSerializer.Serialize(_real.Export(conn.Seat), Packet.JsonOptions);
            _ = conn.SendAsync(Packet.For(PacketKind.State, new StateMsg { ForSeat = conn.Seat, State = json }));
        }

        /// <summary>Пакет от связи (фоновый поток) - разбор в потоке UI.</summary>
        private void OnNetPacket(Packet packet) =>
            Dispatcher.BeginInvoke(new Action(() => HandlePacket(packet, _link)));

        private void OnPeerPacket(NetConnection conn, Packet packet) =>
            Dispatcher.BeginInvoke(new Action(() => HandlePacket(packet, conn)));

        private void HandlePacket(Packet packet, NetConnection? from)
        {
            switch (packet.Kind)
            {
                case PacketKind.State:
                    StateMsg? s = packet.Payload<StateMsg>();
                    if (s == null || s.State.Length == 0) return;
                    try
                    {
                        GameStateDto? dto = JsonSerializer.Deserialize<GameStateDto>(s.State, Packet.JsonOptions);
                        if (dto == null) return;
                        _engine.ImportState(dto);
                        _stateArrived = true;
                    }
                    catch (JsonException) { return; } // битый пакет - стол без изменений
                    AfterStateArrived();
                    Render();
                    break;

                case PacketKind.Action when _real != null:
                    // Гость прислал действие - применяем к авторитету и рассылаем новый стол.
                    ActionMsg? am = packet.Payload<ActionMsg>();
                    PlayerAction? act = am == null
                        ? null
                        : JsonSerializer.Deserialize<PlayerAction>(am.D, Packet.JsonOptions);
                    if (act == null || act.K.Length == 0) return;
                    int seat = from?.Seat ?? am!.Seat;
                    _lastKind = act.K;
                    try
                    {
                        _real.Apply(act, seat);
                        _uiMessage = string.Empty;
                        PushState();
                    }
                    catch (InvalidOperationException ex)
                    {
                        _uiMessage = "⚠ " + ex.Message;
                    }
                    Render();
                    break;

                case PacketKind.Ping when _real != null:
                    // Гость запрашивает текущий стол - отвечаем только ему.
                    if (from != null) PushStateTo(from);
                    else PushState();
                    Render();
                    break;

                case PacketKind.Leave:
                    if (_netLeaving) return;
                    _terminalNotice = true;
                    _uiMessage = "⚠ Соперник покинул стол.";
                    ShowNotice("Соперник покинул стол",
                        "Игрок вышел из партии - продолжить игру не получится.",
                        "нажмите «Хорошо», чтобы закрыть уведомление");
                    break;

                case PacketKind.Error:
                    ErrorMsg? err = packet.Payload<ErrorMsg>();
                    _uiMessage = "⚠ " + (err?.Text ?? "Ошибка связи с соперником.");
                    Render();
                    break;
            }
        }

        /// <summary>После импорта состояния: уведомление о неудачном обмене.</summary>
        private void AfterStateArrived() => CheckMatchFailedNotice();

        /// <summary>Связь оборвалась: показать причину (детали отключения).</summary>
        private void OnNetClosed(NetConnection conn)
        {
            if (_netLeaving) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                // Вежливый Leave уже показан - не перетираем сообщение об уходе.
                if (_netLeaving || _terminalNotice) return;
                _terminalNotice = true;
                _uiMessage = "⚠ Связь с соперником потеряна.";
                ShowNotice("Связь с соперником потеряна",
                    "Соединение со столом разорвано - соперник недоступен. Подключитесь снова, чтобы сыграть ещё.",
                    "нажмите «Хорошо», чтобы закрыть уведомление");
            }));
        }

        /// <summary>Закрытие окна: вернуть главное меню, вежливо сообщить соперникам об уходе, закрыть сокеты.</summary>
        private void Window_Closed(object? sender, EventArgs e)
        {
            // Во время партии главное меню скрыто - при выходе из игры возвращаем его на экран.
            Application.Current.MainWindow?.Show();
            Application.Current.MainWindow?.Activate();

            _revealTimer?.Stop();
            _botTimer?.Stop();
            _botTimer = null;
            if (_netLeaving) return;
            _netLeaving = true;

            if (_link != null)
            {
                _link.Closed -= OnNetClosed;
                _link.PacketReceived -= OnNetPacket;
                // Leave досылается перед обрывом - соперник увидит «соперник покинул стол».
                _ = _link.SendAsync(Packet.For(PacketKind.Leave, new { })).ContinueWith(_ => _link.Dispose());
                return;
            }

            foreach (var kv in _peers)
            {
                var conn = kv.Value;
                conn.Closed -= OnNetClosed;
                _ = conn.SendAsync(Packet.For(PacketKind.Leave, new { })).ContinueWith(_ => conn.Dispose());
            }
            _peers.Clear();
        }

        // ======================= Ряды и раскладка стола =======================

        /// <summary>Создать панели рядов и разложить их по числу игроков.</summary>
        private void BuildSeats()
        {
            int n = _engine.PlayerCount;
            _seats = new SeatPanel[n];

            for (int i = 0; i < n; i++)
            {
                var label = new TextBlock
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    FontSize = 13,
                    FontWeight = FontWeights.Bold,
                    Foreground = NameBrush,
                };
                var cards = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 5, 0, 0),
                };
                var root = new StackPanel();
                root.Children.Add(label);
                root.Children.Add(cards);
                _seats[i] = new SeatPanel { Root = root, Label = label, Cards = cards };
            }

            PlaceSeats();
            ArrangeCenter();
        }

        /// <summary>
        /// Разложить ряды: у каждого игрока свой край стола (свой ряд - снизу),
        /// колода и сброс всегда в центре - при 2, 3 и 4 игроках.
        /// </summary>
        private void PlaceSeats()
        {
            int n = _engine.PlayerCount;
            int viewer = _localSeat;

            // Высота окна и карт: строки и колонки стола должны помещаться без прокрутки.
            double maxHeight = SystemParameters.PrimaryScreenHeight - 70;
            if (maxHeight > Height) Height = Math.Min(maxHeight, 980);

            double inner = Height - WindowChrome;   // места в столе по вертикали
            // Сколько вертикальных «рядов карт» нужно по числу игроков:
            // 2 - две горизонтальные строки; 3 - строка снизу + две боковые колонки;
            // 4 - две строки + две колонки. Остаток уходит под центр (колода/сброс/статус).
            double h = n switch
            {
                2 => (inner - 344) / 2,
                3 => (inner - 44) / 5,
                _ => (inner - 66) / 6,
            };
            SideCardH = Math.Clamp(Math.Floor(h), 76, 132);
            SideCardW = Math.Round(SideCardH * 0.707);

            AddTableSeat(viewer, 2, 1, horizontal: true, VerticalAlignment.Bottom);
            switch (n)
            {
                case 2:
                    // Единственный соперник - напротив.
                    AddTableSeat((viewer + 1) % n, 0, 1, horizontal: true, VerticalAlignment.Top);
                    break;
                case 3:
                    // Соперники по бокам: следующий по ходу - справа, затем - слева.
                    AddTableSeat((viewer + 1) % n, 1, 2, horizontal: false, VerticalAlignment.Center);
                    AddTableSeat((viewer + 2) % n, 1, 0, horizontal: false, VerticalAlignment.Center);
                    break;
                default:
                    // 4 игрока: по часовой - снизу, справа, сверху, слева.
                    AddTableSeat((viewer + 2) % n, 0, 1, horizontal: true, VerticalAlignment.Top);
                    AddTableSeat((viewer + 1) % n, 1, 2, horizontal: false, VerticalAlignment.Center);
                    AddTableSeat((viewer + 3) % n, 1, 0, horizontal: false, VerticalAlignment.Center);
                    break;
            }
        }

        private void AddTableSeat(int seat, int row, int col, bool horizontal, VerticalAlignment valign)
        {
            var sp = _seats[seat];
            sp.Cards.Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical;
            sp.Side = !horizontal;
            sp.Root.VerticalAlignment = valign;
            sp.Root.HorizontalAlignment = HorizontalAlignment.Center;
            TableGrid.Children.Add(sp.Root);
            Grid.SetRow(sp.Root, row);
            Grid.SetColumn(sp.Root, col);
        }

        /// <summary>Положение центральной зоны (колода · статус · сброс) - всегда по центру стола.</summary>
        private void ArrangeCenter()
        {
            // Колода и сброс - в центре стола, статус под ними.
            Grid.SetRow(CenterZone, 1);
            Grid.SetColumn(CenterZone, 1);
            CenterZone.HorizontalAlignment = HorizontalAlignment.Center;
            CenterZone.Width = 640;

            Grid.SetRow(DeckPanel, 0);
            Grid.SetColumn(DeckPanel, 0);
            Grid.SetRow(DiscardPanel, 0);
            Grid.SetColumn(DiscardPanel, 2);
            Grid.SetRow(DrawnSlot, 0);
            Grid.SetColumn(DrawnSlot, 1);
            DrawnSlot.Margin = new Thickness(16, 0, 16, 0);
            Grid.SetRow(StatusPanel, 1);
            Grid.SetColumn(StatusPanel, 0);
            Grid.SetColumnSpan(StatusPanel, 3);
            StatusPanel.Margin = new Thickness(0, 14, 0, 0);
            HintText.MaxWidth = 600;

            // Подписи убираем: счётчик колоды есть в шапке, подписи появятся при наведении.
            DeckCaption.Visibility = Visibility.Collapsed;
            DiscardCaption.Visibility = Visibility.Collapsed;

            // Взятая карта - в размер карт этого стола.
            DrawnCardHost.Width = SideCardW;
            DrawnCardHost.Height = SideCardH;
        }

        // ======================= Отрисовка =======================

        private void Render()
        {
            _showKnown = MemoryToggle.IsChecked == true;
            bool gameOverPhase = _engine.Phase is GamePhase.RoundOver or GamePhase.GameOver;
            int viewer = _localSeat;
            int n = _engine.PlayerCount;

            RoundLabel.Text = $"РАУНД {_engine.RoundNumber}";
            ScoreLabel.Text = string.Join("  ·  ",
                _engine.Players.Select(p => $"{p.Name} {p.TotalScore}"));
            DeckLabel.Text = $"КОЛОДА · {_engine.DrawPileCount}";

            bool myControl = _engine.Phase != GamePhase.Waiting && _engine.InControlIndex == viewer;
            TurnLabel.Text = _engine.Phase switch
            {
                GamePhase.Waiting => n == 2
                    ? $"Ход соперника - {_engine.Players[_engine.Current].Name}"
                    : $"Ход - {_engine.Players[_engine.Current].Name}",
                GamePhase.SetupPeek => $"Просмотр - {_engine.Players[_engine.SetupPlayer].Name}",
                _ => $"Ход - {_engine.CurrentPlayer.Name}" +
                      (_engine.FinalTurn ? " (последний)" : "") +
                      (_engine.CaboCaller != null ? " · CABO!" : ""),
            };
            TurnLabel.Foreground = new SolidColorBrush(myControl ? Color.FromRgb(0xE0, 0xE0, 0xE0) : Color.FromRgb(0xA8, 0xA8, 0xA8));

            // Ожидание чужого хода: стол виден, но нажатия блокируются прозрачным слоем,
            // а в углу стола - надпись, чей сейчас ход.
            bool waiting = _engine.Phase == GamePhase.Waiting;
            WaitBadge.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
            WaitBadgeText.Text = $"ХОД ИГРОКА: {_engine.Players[_engine.Current].Name}";

            DeckCaption.Text = $"КОЛОДА · {_engine.DrawPileCount}";
            DiscardCaption.Text = "СБРОС";

            RenderDeck();
            RenderDiscard();

            for (int s = 0; s < n; s++)
            {
                _seats[s].Label.Text = s == viewer
                    ? $"{_engine.Players[s].Name} - ваш ряд"
                    : _engine.Players[s].Name;
                _seats[s].Label.Foreground = s == viewer ? OwnNameBrush : NameBrush;
                DrawHand(_seats[s], s);
            }

            bool holding = _engine.Phase is GamePhase.HoldingDrawn or GamePhase.MustReplace;
            DrawnSlot.Visibility = holding ? Visibility.Visible : Visibility.Collapsed;
            if (holding && _engine.DrawnCard != null)
            {
                double dw = SideCardW;
                double dh = SideCardH;
                var drawn = MakeCardImage(_engine.DrawnCard, dw, dh, 3);
                DrawnCardHost.Child = drawn;
                // Имя - на самой картинке: панели UIA имен не отдаёт (важно для тестов и скринридеров).
                SetNameRecursive(drawn, $"ваша взятая карта: {_engine.DrawnCard.Display}");
                System.Windows.Automation.AutomationProperties.SetName(
                    DrawnCardHost, $"ваша взятая карта: {_engine.DrawnCard.Display}");
            }

            UpdateDiscardHover();
            UpdateDeckHover();

            StatusText.Text = _engine.StatusText;
            HintText.Text = PhaseHint();
            string message = _engine.LastMessage;
            if (!string.IsNullOrEmpty(_uiMessage)) message = _uiMessage;
            MessageText.Text = message;
            MessageText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;

            bool choose = _engine.Phase == GamePhase.ChooseAction;
            DrawButton.IsEnabled = choose && _engine.DrawPileCount > 0;
            TakeDiscardButton.IsEnabled = choose && _engine.DiscardTop != null;
            CaboButton.IsEnabled = choose && _engine.CaboCaller == null;

            FinishPeekButton.Visibility = _engine.Phase == GamePhase.SetupPeek ? Visibility.Visible : Visibility.Collapsed;
            FinishPeekButton.Content = $"Завершить просмотр ({_engine.SetupPeeksDone}/{GameEngine.SetupPeeks})";

            DiscardButton.Visibility = _engine.Phase == GamePhase.HoldingDrawn ? Visibility.Visible : Visibility.Collapsed;

            // Выбор карт: обычный клик выбирает одну, Shift + клик - несколько.
            // Подтверждение (замена или обмен набором) - клик по взятой карте в центре стола.
            bool canSet = _engine.Phase is GamePhase.HoldingDrawn or GamePhase.MustReplace;
            int selectedCount = canSet ? _engine.MatchSelection.Count : 0;
            SetCancelButton.Visibility = selectedCount >= 1 ? Visibility.Visible : Visibility.Collapsed;

            if (gameOverPhase)
            {
                // Итоги раунда не должны скрывать уведомление - оно всплывает поверх (ZIndex).
                FillResults();
                ResultOverlay.Visibility = Visibility.Visible;
                NoticeOverlay.Visibility = _noticeActive ? Visibility.Visible : Visibility.Collapsed;
                WaitingOverlay.Visibility = Visibility.Collapsed;
                AbilityOverlay.Visibility = Visibility.Collapsed;
            }
            else
            {
                ResultOverlay.Visibility = Visibility.Collapsed;

                if (_noticeActive)
                {
                    // Уведомление игроку - остальные экраны покажем только после «Хорошо»
                    NoticeOverlay.Visibility = Visibility.Visible;
                    WaitingOverlay.Visibility = Visibility.Collapsed;
                    AbilityOverlay.Visibility = Visibility.Collapsed;
                }
                else
                {
                    NoticeOverlay.Visibility = Visibility.Collapsed;

                    bool askAbility = _engine.Phase == GamePhase.ChooseAbility;
                    AbilityOverlay.Visibility = askAbility ? Visibility.Visible : Visibility.Collapsed;
                    WaitingOverlay.Visibility =
                        _engine.Phase == GamePhase.Waiting ? Visibility.Visible : Visibility.Collapsed;

                    if (askAbility)
                        AbilityQuestionText.Text =
                            $"Сброшена карта {_engine.DiscardTop!.Display} - {_engine.DiscardTop.AbilityName}.\nИспользовать способность?";
                }
            }

            SyncRevealOverlay();
            ScheduleBot();
        }

        // ======================= Боты (только хост) =======================

        /// <summary>Если сейчас ходит бот - запланировать его шаг с небольшой паузой.</summary>
        private void ScheduleBot()
        {
            if (_real == null || _netLeaving || _botTimer != null) return;
            if (_real.Phase is GamePhase.RoundOver or GamePhase.GameOver or GamePhase.Waiting) return;

            int seat = _real.InControlIndex;
            if (seat < 0 || seat >= _botDifficulty.Length || _botDifficulty[seat] == null) return;

            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BotStepDelayMs) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (ReferenceEquals(_botTimer, timer)) _botTimer = null;
                RunBotStep();
            };
            _botTimer = timer;
            timer.Start();
        }

        /// <summary>Один шаг бота: выбрать действие, применить к авторитетному движку и разослать стол.</summary>
        private void RunBotStep()
        {
            if (_real == null || _netLeaving) return;
            if (_real.Phase is GamePhase.RoundOver or GamePhase.GameOver or GamePhase.Waiting) return;

            int seat = _real.InControlIndex;
            if (seat < 0 || seat >= _botDifficulty.Length || _botDifficulty[seat] is not BotDifficulty difficulty) return;

            PlayerAction? action = BotPlayer.Choose(_real, seat, difficulty);
            if (action == null) return;

            try
            {
                _real.Apply(action, seat);
                _uiMessage = string.Empty;
            }
            catch (InvalidOperationException)
            {
                // Страховка: если выбранное действие не прошло - простое допустимое, чтобы партия не встала.
                _uiMessage = string.Empty;
                ApplyBotFallback(seat);
            }

            PushState();
            Render();
        }

        private void ApplyBotFallback(int seat)
        {
            if (_real == null) return;
            PlayerAction? safe = BotPlayer.Fallback(_real, seat);
            if (safe == null) return;
            try { _real.Apply(safe, seat); }
            catch (InvalidOperationException) { /* ход уже сменился */ }
        }

        /// <summary>Показ карты: фаза Revealing пришла в состоянии - открыть её на таймере.</summary>
        private void SyncRevealOverlay()
        {
            if (_revealTimer != null) return;
            if (_engine.Phase != GamePhase.Revealing || _engine.RevealCard == null) return;

            string caption = _lastKind switch
            {
                PlayerAction.Kinds.Peek => "Подсмотрите свою карту",
                PlayerAction.Kinds.Spy => "Карта соперника",
                _ => "Смотрите"
            };
            ShowTimedReveal(_engine.RevealCard, caption, () => Act(PlayerAction.Kinds.CompleteReveal));
        }

        /// <summary>Колода: стопка рубашкой вверх.</summary>
        private void RenderDeck()
        {
            bool empty = _engine.DrawPileCount == 0;
            DeckZone.Opacity = empty ? 0.35 : 1.0;
            DeckShade2.Opacity = empty ? 0.2 : 0.9;
            DeckShade3.Opacity = empty ? 0.2 : 0.9;
            if (DeckZone.Child == null)
            {
                DeckZone.Child = MakeBackImage(124, 176, 3);
                // Имя - на всем поддереве: у Border нет своего узла UIA, его видит только картинка.
                SetNameRecursive(DeckZone, "колода");
            }
        }

        /// <summary>Сброс: последние карты лежат кучкой с наклоном, верхняя - кликабельна.</summary>
        private void RenderDiscard()
        {
            DiscardPileView.Children.Clear();
            var pile = _engine.DiscardPile;
            int count = pile.Count;

            if (count == 0)
            {
                var placeholder = new Border
                {
                    Width = 124, Height = 176, CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(Color.FromRgb(0x17, 0x17, 0x17)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x2E, 0x2E)),
                    BorderThickness = new Thickness(1)
                };
                placeholder.Child = new TextBlock
                {
                    Text = "пусто", Foreground = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)),
                    FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                SetNameRecursive(placeholder, "сброс пуст");
                DiscardPileView.Children.Add(placeholder);
                return;
            }

            double[] angles = { -4, 3, -1.5 };
            int start = Math.Max(0, count - 3);
            for (int i = start; i < count; i++)
            {
                bool top = i == count - 1;
                var card = pile[i];
                var border = MakeCardImage(card, 124, 176, 3);
                border.HorizontalAlignment = HorizontalAlignment.Center;
                border.VerticalAlignment = VerticalAlignment.Center;
                var rot = new RotateTransform(angles[(i - start) % angles.Length]);
                border.RenderTransform = rot;
                border.RenderTransformOrigin = new Point(0.5, 0.5);
                if (top)
                    SetNameRecursive(border, $"верх сброса: {card.Display}");
                DiscardPileView.Children.Add(border);
            }
        }

        private void DrawHand(SeatPanel sp, int ownerIndex)
        {
            var panel = sp.Cards;
            panel.Children.Clear();

            bool revealAll = _engine.Phase is GamePhase.RoundOver or GamePhase.GameOver;
            int viewer = _localSeat;
            bool ownRow = ownerIndex == viewer;

            double w = SideCardW;
            double h = SideCardH;
            // У боковых соперников карты лежат повёрнутыми длинной стороной к центру стола.
            double angle = _seats[ownerIndex].Side ? 90 : 0;

            foreach (var card in _engine.Players[ownerIndex].Hand)
            {
                bool faceUp = revealAll || (_showKnown && card.IsKnownBy(viewer));
                var element = faceUp
                    ? MakeCardImage(card, w, h, 4)
                    : MakeCardBack(w, h, 4);
                // Поворот - через LayoutTransform: габариты участия в компоновке
                // считаются уже повёрнутыми, и WPF не режет карту по исходной рамке.
                element.LayoutTransform = CardTransform(angle, 1);
                element.RenderTransformOrigin = new Point(0.5, 0.5);

                bool selectable = IsSelectable(card, ownRow);
                if (selectable)
                {
                    element.BorderBrush = HighlightBrush;
                    element.BorderThickness = new Thickness(2);
                    element.Cursor = Cursors.Hand;

                    // Наведение - как у стопки сброса: карта чуть увеличивается
                    // (поворот уже в LayoutTransform - здесь только масштаб).
                    var hovered = element;
                    hovered.MouseEnter += (_, _) =>
                        hovered.RenderTransform = CardTransform(0, 1.07);
                    hovered.MouseLeave += (_, _) =>
                        hovered.RenderTransform = CardTransform(0, 1);
                }
                if (_engine.MatchSelection.Contains(card))
                {
                    element.BorderBrush = SelectedBrush;
                    element.BorderThickness = new Thickness(3);
                    element.Margin = new Thickness(4, -6, 4, 6); // чуть приподнята
                }

                var captured = card;
                var capturedOwner = ownerIndex;
                element.MouseLeftButtonUp += (_, clickArgs) =>
                {
                    OnCardClick(captured, capturedOwner);
                    // Клик по карте обработан - он не должен считаться кликом «по столу» (отменой выбора).
                    clickArgs.Handled = true;
                };

                string state = faceUp ? $"открыта {card.Display}" : "закрыта";
                int position = panel.Children.Count + 1;
                SetNameRecursive(element, $"карта {position} игрока {ownerIndex + 1}, {state}");

                if (angle == 0)
                {
                    panel.Children.Add(element);
                }
                else
                {
                    // Поворот меняет габариты местами - контейнер держит место в потоке.
                    var host = new Grid { Width = h, Height = w };
                    element.HorizontalAlignment = HorizontalAlignment.Center;
                    element.VerticalAlignment = VerticalAlignment.Center;
                    host.Children.Add(element);
                    panel.Children.Add(host);
                }
            }
        }

        /// <summary>Поворот карты (0°/90°) с масштабом для наведения - центр вращения в центре карты.</summary>
        private static Transform CardTransform(double angle, double scale)
        {
            var group = new TransformGroup();
            group.Children.Add(new RotateTransform(angle));
            group.Children.Add(new ScaleTransform(scale, scale));
            return group;
        }

        private bool IsSelectable(Card card, bool ownRow) => _engine.Phase switch
        {
            GamePhase.SetupPeek => ownRow && _engine.SetupPeeksDone < GameEngine.SetupPeeks,
            GamePhase.HoldingDrawn or GamePhase.MustReplace => ownRow,
            GamePhase.AbilityPeek => ownRow,
            GamePhase.AbilitySpy => !ownRow,
            GamePhase.AbilitySwapFirst => ownRow,
            GamePhase.AbilitySwapSecond => !ownRow,
            _ => false
        };

        // ======================= Обработка кликов =======================

        /// <summary>Клик по карте: превратить в каноническое действие и отправить/применить.</summary>
        private void OnCardClick(Card card, int ownerSeat)
        {
            if (!_stateArrived || _engine.Phase == GamePhase.Waiting) return;
            if (_engine.Phase is GamePhase.RoundOver or GamePhase.GameOver) return;

            bool isMine = ownerSeat == _localSeat;
            int index = _engine.Players[ownerSeat].Hand.IndexOf(card);
            if (index < 0) return;

            // Клик по своей карте после взятия НЕ меняет её сразу, а выделяет:
            // без Shift - ровно одна карта, Shift + клик - несколько для обмена набором.
            // Замена/обмен подтверждаются кликом по взятой карте в центре стола.
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            string? kind = _engine.Phase switch
            {
                GamePhase.SetupPeek when isMine => PlayerAction.Kinds.PeekSetup,
                GamePhase.HoldingDrawn or GamePhase.MustReplace when isMine =>
                    shift ? PlayerAction.Kinds.SetMatch : PlayerAction.Kinds.SetSingle,
                GamePhase.AbilityPeek when isMine => PlayerAction.Kinds.Peek,
                GamePhase.AbilitySpy when !isMine => PlayerAction.Kinds.Spy,
                GamePhase.AbilitySwapFirst when isMine => PlayerAction.Kinds.SwapFirst,
                GamePhase.AbilitySwapSecond when !isMine => PlayerAction.Kinds.SwapSecond,
                _ => null
            };
            if (kind == null) return;

            // Стартовый подсмотр: показываем карту локально (тайна - только своя).
            Card? setupReveal = null;
            if (kind == PlayerAction.Kinds.PeekSetup &&
                !card.IsKnownBy(_localSeat) && !_showKnown)
                setupReveal = card;

            Act(kind, index, target: isMine ? -1 : ownerSeat);

            if (setupReveal != null)
                ShowTimedReveal(setupReveal, "Подсмотрите свою карту", null);
        }

        private void Draw_Click(object sender, RoutedEventArgs e) => Act(PlayerAction.Kinds.DrawDeck);

        private void DeckPile_Click(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true; // клик по колоде не считается кликом «по столу»
            Act(PlayerAction.Kinds.DrawDeck);
        }

        private void TakeDiscard_Click(object sender, RoutedEventArgs e) => Act(PlayerAction.Kinds.TakeDiscard);

        /// <summary>Клик по стопке сброса: пока держите взятую карту - сбросить её, иначе взять верхнюю.</summary>
        private void DiscardPile_Click(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true; // клик по сбросу не считается кликом «по столу»
            if (_engine.Phase == GamePhase.HoldingDrawn) Act(PlayerAction.Kinds.DiscardDrawn);
            else if (_engine.Phase == GamePhase.ChooseAction) Act(PlayerAction.Kinds.TakeDiscard);
        }

        /// <summary>Клик по пустому месту стола снимает выбор карт для обмена набором.</summary>
        private void Table_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_stateArrived) return;
            if (_engine.Phase is not (GamePhase.HoldingDrawn or GamePhase.MustReplace)) return;
            if (_engine.MatchSelection.Count == 0) return;

            Act(PlayerAction.Kinds.SetToggle); // снять выбор
            e.Handled = true;
        }

        private void DiscardPile_MouseEnter(object sender, MouseEventArgs e)
        {
            _discardHovered = true;
            DiscardPileView.RenderTransform = new ScaleTransform(1.08, 1.08);
            UpdateDiscardHover();
        }

        private void DiscardPile_MouseLeave(object sender, MouseEventArgs e)
        {
            _discardHovered = false;
            DiscardPileView.RenderTransform = new ScaleTransform(1, 1);
            DiscardHoverLabel.Visibility = Visibility.Collapsed;
        }

        /// <summary>Надпись под сбросом при наведении - подсказывает действие для текущей фазы.</summary>
        private void UpdateDiscardHover()
        {
            if (!_discardHovered)
            {
                DiscardHoverLabel.Visibility = Visibility.Collapsed;
                return;
            }

            string text = _engine.Phase switch
            {
                GamePhase.HoldingDrawn => "СБРОСИТЬ ВЗЯТУЮ",
                GamePhase.ChooseAction when _engine.DiscardTop != null => "ВЗЯТЬ ЭТУ КАРТУ",
                _ => string.Empty
            };

            DiscardHoverLabel.Text = text;
            DiscardHoverLabel.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void DeckPile_MouseEnter(object sender, MouseEventArgs e)
        {
            _deckHovered = true;
            DeckPileView.RenderTransform = new ScaleTransform(1.08, 1.08);
            UpdateDeckHover();
        }

        private void DeckPile_MouseLeave(object sender, MouseEventArgs e)
        {
            _deckHovered = false;
            DeckPileView.RenderTransform = new ScaleTransform(1, 1);
            DeckHoverLabel.Visibility = Visibility.Collapsed;
        }

        /// <summary>Надпись под колодой при наведении - подсказывает действие для текущей фазы.</summary>
        private void UpdateDeckHover()
        {
            if (!_deckHovered)
            {
                DeckHoverLabel.Visibility = Visibility.Collapsed;
                return;
            }

            string text = _engine.Phase switch
            {
                GamePhase.ChooseAction when _engine.DrawPileCount > 0 => "ВЗЯТЬ КАРТУ",
                _ => string.Empty
            };

            DeckHoverLabel.Text = text;
            DeckHoverLabel.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Discard_Click(object sender, RoutedEventArgs e) => Act(PlayerAction.Kinds.DiscardDrawn);

        private void SetCancel_Click(object sender, RoutedEventArgs e) => Act(PlayerAction.Kinds.SetToggle);

        /// <summary>
        /// Клик по взятой карте в центре стола подтверждает выбор: одна выбранная карта заменяется
        /// взятой, несколько выбранных (Shift) - обмен набором «N → 1».
        /// </summary>
        private void DrawnSlot_Click(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true; // не считать кликом «по столу» (он снимает выбор)
            if (!_stateArrived) return;
            if (_engine.Phase is not (GamePhase.HoldingDrawn or GamePhase.MustReplace)) return;

            int count = _engine.MatchSelection.Count;
            if (count == 0) return;

            if (count == 1)
            {
                var hand = _engine.Players[_localSeat].Hand;
                int index = hand.IndexOf(_engine.MatchSelection[0]);
                if (index >= 0) Act(PlayerAction.Kinds.Replace, index);
                return;
            }

            Act(PlayerAction.Kinds.SetConfirm);
            CheckMatchFailedNotice();
        }

        private void DrawnSlot_MouseEnter(object sender, MouseEventArgs e) =>
            DrawnCardHost.RenderTransform = new ScaleTransform(1.06, 1.06);

        private void DrawnSlot_MouseLeave(object sender, MouseEventArgs e) =>
            DrawnCardHost.RenderTransform = new ScaleTransform(1, 1);

        /// <summary>Неудачный обмен: показать разъяснение (один раз).</summary>
        private void CheckMatchFailedNotice()
        {
            if (!_engine.MatchFailed || _noticeActive || _matchNoticeShown) return;

            _matchNoticeShown = true;
            ShowNotice("Обмен не удался",
                _engine.LastMessage +
                "\n\nПравило Cabo: в набор идут только карты одного достоинства. " +
                "Иначе они показываются сопернику, остаются у вас, взятая карта уходит в сброс, " +
                "а этот ход считается потерянным.",
                "нажмите «Хорошо», чтобы вернуться к столу");
        }

        /// <summary>Модальное уведомление поверх любого экрана (уход, обрыв, обмен).</summary>
        private void ShowNotice(string title, string body, string hint)
        {
            NoticeTitleText.Text = title;
            NoticeBodyText.Text = body;
            NoticeHintText.Text = hint;
            _noticeActive = true;
            Render();
            NoticeOkButton.Focus();
        }

        /// <summary>Уведомление закрыто.</summary>
        private void NoticeOk_Click(object sender, RoutedEventArgs e)
        {
            _noticeActive = false;
            Render();
        }

        private void Rules_Click(object sender, RoutedEventArgs e) => new RulesWindow().ShowDialog();

        private void Cabo_Click(object sender, RoutedEventArgs e) => Act(PlayerAction.Kinds.Cabo);

        private void FinishPeek_Click(object sender, RoutedEventArgs e) => Act(PlayerAction.Kinds.FinishSetup);

        private void AbilityYes_Click(object sender, RoutedEventArgs e) => Act(PlayerAction.Kinds.Ability, flag: true);

        private void AbilityNo_Click(object sender, RoutedEventArgs e) => Act(PlayerAction.Kinds.Ability, flag: false);

        private void NextRound_Click(object sender, RoutedEventArgs e) => Act(PlayerAction.Kinds.NextRound);

        private void NewGame_Click(object sender, RoutedEventArgs e) => Act(PlayerAction.Kinds.NewGame);

        private void Memory_Changed(object sender, RoutedEventArgs e)
        {
            if (_engine == null) return; // чекбокс срабатывает ещё при разборе XAML
            Render();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            if (NoticeOverlay.Visibility == Visibility.Visible)
            {
                _noticeActive = false;
                Render();
                e.Handled = true;
            }
        }

        private void Menu_Click(object sender, RoutedEventArgs e)
        {
            _revealTimer?.Stop();
            // Главное меню вернётся само при закрытии окна (Window_Closed).
            Close();
        }

        // ======================= Подсказки правил (для новичков) =======================

        /// <summary>Короткий совет по текущей фазе - одна строка, дополняет строку состояния.</summary>
        private string PhaseHint()
        {
            return _engine.Phase switch
            {
                GamePhase.SetupPeek =>
                    "Эти две карты до конца раунда знаете только вы - запомните их.",

                GamePhase.ChooseAction =>
                    "Колода: 7-12 дают способность · Сброс: без способности · CABO: +5 за ошибку.",

                GamePhase.HoldingDrawn =>
                    "Выберите карту (Shift - несколько) и кликните по взятой в центре - замена или обмен.",

                GamePhase.MustReplace =>
                    "Выберите свою карту (Shift - несколько) и кликните по взятой в центре.",

                GamePhase.ChooseAbility =>
                    "7-8 подсмотреть · 9-10 шпион · 11-12 обмен · можно отказаться.",

                GamePhase.AbilityPeek =>
                    "Выберите свою карту - её увидите только вы.",

                GamePhase.AbilitySpy =>
                    "Выберите чужую карту - никто не узнает.",

                GamePhase.AbilitySwapFirst =>
                    "Выберите свою карту - она перейдёт сопернику.",

                GamePhase.AbilitySwapSecond =>
                    "Теперь выберите карту соперника - обмен вслепую.",

                GamePhase.Revealing => "Запомните карту - она сейчас закроется.",

                GamePhase.Waiting => "Стол обновится сам, когда соперник сходит.",

                GamePhase.RoundOver =>
                    "Меньше всех - 0 очков · ошибка с CABO - +5 · камикадзе - 0 и 50.",

                GamePhase.GameOver => "Партия окончена - нажмите «Новая игра».",

                _ => string.Empty
            };
        }

        // ======================= Оверлей показа карты =======================

        private void ShowTimedReveal(Card card, string caption, Action? onDone, double seconds = 3)
        {
            _revealTimer?.Stop();

            RevealCardHost.Child = MakeCardImage(card, 168, 238, 4);
            RevealCaptionText.Text = caption;

            int remaining = (int)Math.Ceiling(seconds);
            RevealCountdownText.Text = $"{remaining} с…";
            RevealOverlay.Visibility = Visibility.Visible;

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) =>
            {
                remaining--;
                if (remaining > 0)
                {
                    RevealCountdownText.Text = $"{remaining} с…";
                    return;
                }
                timer.Stop();
                if (ReferenceEquals(_revealTimer, timer)) _revealTimer = null;
                RevealOverlay.Visibility = Visibility.Collapsed;
                onDone?.Invoke();
            };
            _revealTimer = timer;
            timer.Start();
        }

        // ======================= Оверлей итогов =======================

        private void FillResults()
        {
            var r = _engine.LastResult;
            if (r == null) return;

            var players = _engine.Players;

            ResultTitleText.Text = r.GameOver
                ? $"Победил {players[r.GameWinner].Name}"
                : "Раунд окончен";

            ResultHandsText.Text = string.Join("\n",
                players.Select((p, i) =>
                    $"{p.Name}: {string.Join(" ", p.Hand.Select(c => c.Display))}  =  {r.SumOfCards[i]} очк."));

            ResultRoundText.Text = "За раунд:  " + string.Join("   ·   ",
                players.Select((p, i) => $"{p.Name} +{r.RoundScores[i]}"));

            ResultTotalText.Text = "Всего:  " + string.Join("   ·   ",
                players.Select((p, i) => $"{p.Name} {r.TotalsAfter[i]}"));

            ResultNotesText.Text = string.Join("\n", r.Notes);
            ResultNotesText.Visibility = r.Notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            NextRoundButton.Visibility = r.GameOver ? Visibility.Collapsed : Visibility.Visible;
            NewGameButton.Visibility = r.GameOver ? Visibility.Visible : Visibility.Collapsed;
        }

        // ======================= Карты (картинки из Assets/cards) =======================

        private static ImageSource LoadImage(string file)
        {
            if (ImageCache.TryGetValue(file, out var cached)) return cached;
            var bmp = new BitmapImage(new Uri($"pack://application:,,,/Assets/cards/{file}", UriKind.Absolute));
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.Freeze();
            ImageCache[file] = bmp;
            return bmp;
        }

        private static Border MakeCardImage(Card card, double width, double height, double inset) =>
            WrapImage(LoadImage($"card_{card.Value}.png"), width, height, inset);

        private static Border MakeCardBack(double width, double height, double inset) =>
            WrapImage(LoadImage("card_back.png"), width, height, inset);

        private static Border MakeBackImage(double width, double height, double inset) =>
            WrapImage(LoadImage("card_back.png"), width, height, inset);

        private static Border WrapImage(ImageSource source, double width, double height, double inset)
        {
            var image = new Image
            {
                Source = source,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(inset)
            };

            return new Border
            {
                Width = width,
                Height = height,
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A)),
                BorderBrush = CardEdge,
                BorderThickness = new Thickness(1),
                Child = image
            };
        }

        /// <summary>Проставить имя доступности по всему поддереву (иначе UIA не видит Border/Grid).</summary>
        private static void SetNameRecursive(DependencyObject root, string name)
        {
            System.Windows.Automation.AutomationProperties.SetName(root, name);
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
                SetNameRecursive(VisualTreeHelper.GetChild(root, i), name);
        }
    }
}
