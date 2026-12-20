using System;
using System.Collections.Generic;
using System.Linq;

namespace CaboGame.Models
{
    public enum GamePhase
    {
        /// <summary>Стартовый просмотр: игрок подсматривает до 2 своих карт.</summary>
        SetupPeek,
        /// <summary>Выбор действия: колода / сброс / CABO.</summary>
        ChooseAction,
        /// <summary>Взята карта из колоды - её нужно сбросить или положить в руку.</summary>
        HoldingDrawn,
        /// <summary>Взята карта из сброса - обязательный обмен на свою карту.</summary>
        MustReplace,
        /// <summary>Решение: использовать способность сброшенной карты выбора.</summary>
        ChooseAbility,
        AbilityPeek,
        AbilitySpy,
        AbilitySwapFirst,
        AbilitySwapSecond,
        /// <summary>Карта показывается игроку (таймер закрытия - на стороне UI).</summary>
        Revealing,
        /// <summary>
        /// Сетевой режим: за пультом соперник - зритель ждёт.
        /// Состояние отображения, авторитетный движок в эту фазу не входит.
        /// </summary>
        Waiting,
        RoundOver,
        GameOver
    }

    /// <summary>Результат раунда: очки, штрафы, итоги.</summary>
    public sealed class RoundResult
    {
        public int[] SumOfCards { get; init; } = new int[2];
        public int[] RoundScores { get; init; } = new int[2];
        public int[] TotalsAfter { get; init; } = new int[2];
        public List<string> Notes { get; init; } = new List<string>();
        public int RoundWinner { get; init; } = -1;
        public bool GameOver { get; init; }
        public int GameWinner { get; init; } = -1;
    }

    /// <summary>
    /// Движок игры Cabo для 2-4 игроков (сетевая партия; авторитет - у хоста).
    /// Содержит только правила, не зависит от WPF - легко тестировать.
    /// </summary>
    public sealed partial class GameEngine
    {
        public const int MinPlayers = 2;
        public const int MaxPlayers = 4;
        public const int HandSize = 4;
        public const int SetupPeeks = 2;
        public const int TargetScore = 100;
        public const int CaboPenalty = 5;
        public const int KamikazeReward = 50;

        private Deck _deck = new Deck();
        private readonly List<Card> _discard = new List<Card>();
        private Card? _swapPending;

        /// <summary>Сколько игроков после вызова CABO успевает сделать последний ход.</summary>
        private int _finalTurnsLeft;

        public Player[] Players { get; }

        public int RoundNumber { get; private set; }
        public int Current { get; private set; }
        public int StartingPlayer { get; private set; }
        public GamePhase Phase { get; private set; }

        /// <summary>Карта, взятая из колоды или сброса и ожидающая решения.</summary>
        public Card? DrawnCard { get; private set; }

        /// <summary>Карта, которую нужно показать игроку (способность Peek/Spy).</summary>
        public Card? RevealCard { get; private set; }

        /// <summary>Выбранные игроком карты для обмена-набора (2-4 одинаковых).</summary>
        public List<Card> MatchSelection { get; } = new List<Card>();

        public bool SelectingSet { get; private set; }

        public int? CaboCaller { get; private set; }

        /// <summary>Игрок, чей ход - последний после вызова CABO.</summary>
        public bool FinalTurn { get; private set; }

        /// <summary>Счётчик «кто за пультом»: UI показывает экран передачи при каждом изменении.</summary>
        public int ControlStamp { get; private set; }

        public int SetupPlayer { get; private set; }
        public int SetupPeeksDone { get; private set; }

        public string LastMessage { get; private set; } = string.Empty;

        /// <summary>Установлено в true, если обмен набором провалился (UI показывает предупреждение).</summary>
        public bool MatchFailed { get; private set; }

        public RoundResult? LastResult { get; private set; }

        public int DrawPileCount => _deck.Count;
        public Card? DiscardTop => _discard.Count > 0 ? _discard[^1] : null;
        public IReadOnlyList<Card> DiscardPile => _discard;

        /// <summary>Индекс игрока, который сейчас «за пультом» (смотрит на экран).</summary>
        public int InControlIndex => Phase == GamePhase.SetupPeek ? SetupPlayer : Current;

        public Player CurrentPlayer => Players[Current];

        /// <summary>Следующее место по кругу.</summary>
        public int NextSeat(int seat) => (seat + 1) % Players.Length;

        /// <summary>Сосед по ходу (для двух игроков - единственный соперник).</summary>
        public Player Opponent => Players[NextSeat(Current)];

        /// <summary>Число игроков за столом (2-4).</summary>
        public int PlayerCount => Players.Length;

        /// <summary>Создать стол на 2-4 игроков (по имени на место).</summary>
        public GameEngine(params string[] names)
        {
            if (names == null || names.Length == 0)
                names = new[] { "Игрок 1", "Игрок 2" };
            if (names.Length is < MinPlayers or > MaxPlayers)
                throw new ArgumentException($"За столом может быть от {MinPlayers} до {MaxPlayers} игроков.");

            Players = new Player[names.Length];
            for (int i = 0; i < names.Length; i++)
                Players[i] = new Player(string.IsNullOrWhiteSpace(names[i]) ? $"Игрок {i + 1}" : names[i]);
            NewGame();
        }

        public void NewGame()
        {
            foreach (var p in Players)
            {
                p.TotalScore = 0;
                p.UsedScoreReset = false;
            }
            StartNextRound(0);
        }

        public void StartNextRound(int startingPlayer)
        {
            RoundNumber++;
            StartingPlayer = startingPlayer;
            Current = startingPlayer;

            _deck = new Deck();
            _discard.Clear();
            LastResult = null;
            CaboCaller = null;
            FinalTurn = false;
            DrawnCard = null;
            RevealCard = null;
            _swapPending = null;
            MatchSelection.Clear();
            SelectingSet = false;
            LastMessage = string.Empty;
            _finalTurnsLeft = 0;

            foreach (var p in Players) p.Hand.Clear();

            for (int i = 0; i < HandSize; i++)
                foreach (var p in Players)
                {
                    var card = _deck.Draw();
                    if (card != null) p.Hand.Add(card);
                }

            var first = _deck.Draw();
            if (first != null) _discard.Add(first);

            SetupPlayer = startingPlayer;
            SetupPeeksDone = 0;
            Phase = GamePhase.SetupPeek;
            ControlStamp++;
            LastMessage = "Раунд начинается: каждый игрок подсматривает 2 из своих 4 карт.";
        }

        // ======================= Стартовый просмотр =======================

        public void PeekSetupCard(Card card)
        {
            Ensure(Phase == GamePhase.SetupPeek, "Сейчас не время подсматривать карты.");
            if (SetupPeeksDone >= SetupPeeks) return;

            var hand = Players[SetupPlayer].Hand;
            if (!hand.Contains(card) || card.IsKnownBy(SetupPlayer)) return;

            card.RevealTo(SetupPlayer);
            SetupPeeksDone++;
        }

        public void FinishSetupPeek()
        {
            Ensure(Phase == GamePhase.SetupPeek, "Просмотр уже завершён.");

            // Каждый игрок по очереди подсматривает свои 2 карты - по кругу от стартового.
            int next = NextSeat(SetupPlayer);
            if (next != StartingPlayer)
            {
                SetupPlayer = next;
                SetupPeeksDone = 0;
            }
            else
            {
                Current = StartingPlayer;
                SetupPlayer = StartingPlayer;
                Phase = GamePhase.ChooseAction;
                LastMessage = string.Empty;
            }
            ControlStamp++;
        }

        // ======================= Основные действия хода =======================

        public void DrawFromDeck()
        {
            Ensure(Phase == GamePhase.ChooseAction, "Сейчас нельзя брать карту из колоды.");

            if (_deck.Count == 0) ReshuffleDiscardIntoDeck();
            if (_deck.Count == 0) { EndRound(); return; }

            DrawnCard = _deck.Draw()!;
            DrawnCard.RevealTo(Current);
            MatchSelection.Clear();
            SelectingSet = false;
            Phase = GamePhase.HoldingDrawn;
            LastMessage = $"Вы взяли {DrawnCard.Display}.";
        }

        public void TakeFromDiscard()
        {
            Ensure(Phase == GamePhase.ChooseAction, "Сейчас нельзя брать карту из сброса.");
            if (DiscardTop == null) throw new InvalidOperationException("Сброс пуст - возьмите карту из колоды.");

            DrawnCard = _discard[^1];
            _discard.RemoveAt(_discard.Count - 1);
            DrawnCard.RevealTo(Current);
            MatchSelection.Clear();
            SelectingSet = false;
            Phase = GamePhase.MustReplace;
            LastMessage = $"Вы взяли {DrawnCard.Display} - замените им одну из своих карт.";
        }

        /// <summary>Сбросить карту, взятую из колоды (способность спрашивается отдельно).</summary>
        public void DiscardDrawnCard()
        {
            Ensure(Phase == GamePhase.HoldingDrawn, "Сбрасывать пока нечего.");

            var card = DrawnCard!;
            DrawnCard = null;
            PutOnDiscard(card);

            if (card.IsChoiceCard)
                Phase = GamePhase.ChooseAbility;
            else
                EndTurn();
        }

        /// <summary>Решение игрока: использовать способность только что сброшенной карты или нет.</summary>
        public void ResolveAbilityChoice(bool use)
        {
            Ensure(Phase == GamePhase.ChooseAbility, "Способность сейчас не активна.");
            var top = DiscardTop ?? throw new InvalidOperationException("Сброс пуст.");

            if (!use)
            {
                EndTurn();
                return;
            }

            Phase = top.Ability switch
            {
                CardAbility.Peek => GamePhase.AbilityPeek,
                CardAbility.Spy => GamePhase.AbilitySpy,
                CardAbility.Swap => GamePhase.AbilitySwapFirst,
                _ => throw new InvalidOperationException("У этой карты нет способности.")
            };
            LastMessage = top.AbilityName;
        }

        /// <summary>Одиночный обмен: взятая карта занимает место выбранной.</summary>
        public void ReplaceWithOwnCard(Card card)
        {
            Ensure(Phase is GamePhase.HoldingDrawn or GamePhase.MustReplace,
                "Сейчас нельзя менять карты.");

            var hand = CurrentPlayer.Hand;
            int index = hand.IndexOf(card);
            if (index < 0) return;

            var placed = card;
            hand[index] = DrawnCard!;
            DrawnCard = null;
            PutOnDiscard(placed);

            MatchSelection.Clear();
            SelectingSet = false;
            LastMessage = $"{placed.Display} ушла в сброс.";
            EndTurn();
        }

        // ======================= Обмен набором (2-4 одинаковых) =======================

        /// <summary>Снять выбор карт для обмена набором (клик по столу или кнопка «Отмена»).</summary>
        public void ClearMatchSelection()
        {
            MatchSelection.Clear();
            SelectingSet = false;
        }

        /// <summary>Обычный клик (без Shift): выбрать ровно одну карту; повторный клик по ней снимает выбор.</summary>
        public void SelectSingleMatchCard(Card card)
        {
            Ensure(Phase is GamePhase.HoldingDrawn or GamePhase.MustReplace,
                "Обмен набором доступен только после взятия карты.");
            if (!CurrentPlayer.Hand.Contains(card)) return;

            if (MatchSelection.Count == 1 && ReferenceEquals(MatchSelection[0], card))
            {
                MatchSelection.Clear();
                SelectingSet = false;
                return;
            }

            MatchSelection.Clear();
            MatchSelection.Add(card);
            SelectingSet = true;
        }

        /// <summary>
        /// Переключить карту в наборе для обмена (Shift + клик). Доступно всегда после взятия карты -
        /// даже если игрок не знает значений закрытых карт: совпадение проверяется при подтверждении.
        /// </summary>
        public void ToggleMatchCard(Card card)
        {
            Ensure(Phase is GamePhase.HoldingDrawn or GamePhase.MustReplace,
                "Обмен набором доступен только после взятия карты.");
            if (!CurrentPlayer.Hand.Contains(card)) return;

            if (MatchSelection.Contains(card)) MatchSelection.Remove(card);
            else MatchSelection.Add(card);

            SelectingSet = MatchSelection.Count > 0;
        }

        public void ConfirmSetExchange()
        {
            Ensure(Phase is GamePhase.HoldingDrawn or GamePhase.MustReplace,
                "Обмен набором доступен только после взятия карты.");
            if (MatchSelection.Count < 2)
                throw new InvalidOperationException("Выберите не менее двух одинаковых карт.");

            var hand = CurrentPlayer.Hand;
            bool isMatch = MatchSelection.Select(c => c.Value).Distinct().Count() == 1;

            if (isMatch)
            {
                foreach (var c in MatchSelection) hand.Remove(c);
                foreach (var c in MatchSelection) PutOnDiscard(c);
                hand.Add(DrawnCard!);
                MatchFailed = false;
                LastMessage = $"Набор совпал: {MatchSelection.Count} карт заменены одной картой {DrawnCard!.Display}.";
                DrawnCard = null;
                MatchSelection.Clear();
                SelectingSet = false;
                EndTurn();
                return;
            }

            // Провал: карты показаны всем, возвращены на место; взятая карта в сброс, ход потерян.
            foreach (var c in MatchSelection) c.RevealToAll();
            MatchFailed = true;
            var failed = MatchSelection.Select(c => c.Display).ToList();
            LastMessage = "КАРТЫ НЕ СОВПАЛИ (" + string.Join(", ", failed) + "): " +
                          "показаны всем, остались на месте, взятая карта идёт в сброс. Ход потерян.";

            if (DrawnCard != null) PutOnDiscard(DrawnCard);
            DrawnCard = null;
            MatchSelection.Clear();
            SelectingSet = false;
            EndTurn();
        }

        // ======================= Способности =======================

        public void UsePeek(Card card)
        {
            Ensure(Phase == GamePhase.AbilityPeek, "Способность «подсмотреть» не активна.");
            if (!CurrentPlayer.Hand.Contains(card)) return;

            card.RevealTo(Current);
            RevealCard = card;
            Phase = GamePhase.Revealing;
        }

        public void UseSpy(Card card)
        {
            Ensure(Phase == GamePhase.AbilitySpy, "Способность «шпион» не активна.");
            int owner = FindOwner(card);
            Ensure(owner >= 0 && owner != Current, "Эта карта не принадлежит сопернику.");

            card.RevealTo(Current);
            RevealCard = card;
            Phase = GamePhase.Revealing;
        }

        public void SelectSwapFirst(Card card)
        {
            Ensure(Phase == GamePhase.AbilitySwapFirst, "Обмен не активен.");
            if (!CurrentPlayer.Hand.Contains(card)) return;

            _swapPending = card;
            Phase = GamePhase.AbilitySwapSecond;
            LastMessage = "Теперь выберите карту соперника (без подсмотра).";
        }

        public void SelectSwapSecond(Card card)
        {
            Ensure(Phase == GamePhase.AbilitySwapSecond, "Обмен не активен.");

            var mine = CurrentPlayer.Hand;
            int owner = FindOwner(card);
            if (owner < 0 || owner == Current) return;
            var theirs = Players[owner].Hand;

            int i = mine.IndexOf(_swapPending!);
            int j = theirs.IndexOf(card);
            if (i < 0 || j < 0) return;

            (mine[i], theirs[j]) = (theirs[j], mine[i]);
            _swapPending = null;
            LastMessage = "Карты обменяны вслепую.";
            EndTurn();
        }

        /// <summary>Найти владельца карты среди всех рукояток; -1 - не найдена.</summary>
        private int FindOwner(Card card)
        {
            for (int i = 0; i < Players.Length; i++)
                if (Players[i].Hand.Contains(card)) return i;
            return -1;
        }

        /// <summary>Закрыть показанную карту и завершить ход (после Peek/Spy).</summary>
        public void CompleteReveal()
        {
            Ensure(Phase == GamePhase.Revealing, "Нечего закрывать.");
            RevealCard = null;
            EndTurn();
        }

        // ======================= CABO и конец раунда =======================

        public void CallCabo()
        {
            Ensure(Phase == GamePhase.ChooseAction, "CABO можно позвать только вместо взятия карты.");
            Ensure(CaboCaller == null, "CABO уже позван.");

            CaboCaller = Current;
            FinalTurn = true;
            // После CABO каждый из остальных игроков делает ещё один ход - по кругу.
            _finalTurnsLeft = Players.Length - 1;
            Current = NextSeat(Current);
            Phase = GamePhase.ChooseAction;
            LastMessage = _finalTurnsLeft == 1
                ? $"{Players[CaboCaller.Value].Name} позвал CABO! У соперника один последний ход."
                : $"{Players[CaboCaller.Value].Name} позвал CABO! У остальных игроков - по одному последнему ходу.";
            ControlStamp++;
        }

        private void EndTurn()
        {
            DrawnCard = null;
            RevealCard = null;
            _swapPending = null;
            MatchSelection.Clear();
            SelectingSet = false;

            if (FinalTurn)
            {
                _finalTurnsLeft--;
                if (_finalTurnsLeft <= 0)
                {
                    EndRound();
                    return;
                }
            }

            Current = NextSeat(Current);
            Phase = GamePhase.ChooseAction;
            ControlStamp++;
        }

        private void EndRound()
        {
            var result = ScoreRound();
            LastResult = result;
            LastMessage = string.Empty;
            Phase = result.GameOver ? GamePhase.GameOver : GamePhase.RoundOver;
            ControlStamp++;
        }

        // ======================= Начисление очков =======================

        private RoundResult ScoreRound()
        {
            int n = Players.Length;
            var sums = Players.Select(p => p.HandValue).ToArray();
            var kamikaze = Players.Select(p => p.IsKamikaze).ToArray();
            var scores = new int[n];
            var notes = new List<string>();

            if (kamikaze.Any(k => k))
            {
                for (int i = 0; i < n; i++)
                {
                    scores[i] = kamikaze[i] ? 0 : KamikazeReward;
                    if (kamikaze[i])
                        notes.Add($"{Players[i].Name}: КАМИКАДЗЕ (две 12 и две 13) - 0 очков, остальным по {KamikazeReward}!");
                }
            }
            else
            {
                int min = sums.Min();
                int leaders = sums.Count(s => s == min);

                for (int i = 0; i < n; i++)
                    scores[i] = sums[i] == min ? 0 : sums[i] + (CaboCaller == i ? CaboPenalty : 0);

                if (leaders > 1 && CaboCaller == null)
                    notes.Add($"Ничья за низкий счёт ({leaders} игрока) - лидеры получают 0 очков.");

                if (CaboCaller is int cc)
                {
                    if (sums[cc] == min)
                        notes.Add($"{Players[cc].Name} верно позвал CABO - 0 очков за раунд.");
                    else
                        notes.Add($"{Players[cc].Name} ошибся с CABO - штраф +{CaboPenalty} очка.");
                }
            }

            for (int i = 0; i < n; i++)
            {
                Players[i].TotalScore += scores[i];

                if (Players[i].TotalScore == TargetScore && !Players[i].UsedScoreReset)
                {
                    Players[i].TotalScore = TargetScore / 2;
                    Players[i].UsedScoreReset = true;
                    notes.Add($"{Players[i].Name}: ровно 100 очков - счёт сброшен до 50 (раз за игру).");
                }
            }

            // Ничья по очкам раунда: победителем считается тот, кто дальше от стартового места.
            int roundWinner = PickBest(scores, StartingPlayer, preferLast: true);

            bool gameOver = Players.Any(p => p.TotalScore > TargetScore);
            int gameWinner = -1;

            if (gameOver)
            {
                // Меньше всего очков; при равенстве - кто лучше сыграл последний раунд,
                // и далее - меньший номер места.
                var totals = Players.Select(p => p.TotalScore).ToArray();
                int best = PickBest(totals, StartingPlayer, preferLast: false);
                var tied = Enumerable.Range(0, n).Where(i => totals[i] == totals[best]).ToArray();
                if (tied.Length > 1)
                    best = PickBest(
                        Enumerable.Range(0, n).Select(i => tied.Contains(i) ? scores[i] : int.MaxValue).ToArray(),
                        StartingPlayer, preferLast: false);
                gameWinner = best;

                notes.Add($"Игра окончена: у {Players[gameWinner].Name} меньше очков всего.");
            }

            return new RoundResult
            {
                SumOfCards = sums,
                RoundScores = scores,
                TotalsAfter = Players.Select(p => p.TotalScore).ToArray(),
                Notes = notes,
                RoundWinner = roundWinner,
                GameOver = gameOver,
                GameWinner = gameWinner
            };
        }

        /// <summary>
        /// Индекс лучшего (минимального) значения. При равенстве:
        /// preferLast - кто дальше от стартового места (ничьи в раунде),
        /// иначе - кто ближе к началу списка мест.
        /// </summary>
        private static int PickBest(int[] values, int fromSeat, bool preferLast)
        {
            int min = values.Min();
            int best = preferLast ? -1 : int.MaxValue;
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] != min) continue;
                if (preferLast)
                {
                    int dist = (i - fromSeat + values.Length * 2) % values.Length;
                    int bestDist = best < 0 ? -1 : (best - fromSeat + values.Length * 2) % values.Length;
                    if (best < 0 || dist > bestDist) best = i;
                }
                else if (i < best)
                {
                    best = i;
                }
            }
            return best < 0 ? fromSeat : best;
        }

        // ======================= Вспомогательные =======================

        private void PutOnDiscard(Card card)
        {
            card.RevealToAll(); // карта в сбросе лежит рубашкой вниз - её видят все
            _discard.Add(card);
        }

        private void ReshuffleDiscardIntoDeck()
        {
            if (_discard.Count <= 1) return;

            var top = _discard[^1];
            _discard.RemoveAt(_discard.Count - 1);
            _deck.Refill(_discard);
            _discard.Clear();
            _discard.Add(top);
            LastMessage = "Колода пуста - остаток сброса перемешан в новую колоду.";
        }

        /// <summary>Короткая строка состояния по текущей фазе (для центра стола).</summary>
        public string StatusText => Phase switch
        {
            GamePhase.SetupPeek =>
                $"{Players[SetupPlayer].Name}: откройте {SetupPeeks} свои карты ({SetupPeeksDone}/{SetupPeeks})",
            GamePhase.ChooseAction =>
                (FinalTurn
                    ? "Последний ход после CABO: "
                    : "Ваш ход: ") + "возьмите карту из колоды или сброса - либо позовите CABO.",
            GamePhase.HoldingDrawn =>
                $"Взятая карта: {DrawnCard!.Display}. Выберите свою карту и кликните по взятой в центре.",
            GamePhase.MustReplace =>
                $"Карта {DrawnCard!.Display} из сброса: выберите свою и кликните по взятой в центре.",
            GamePhase.ChooseAbility =>
                $"Способность карты {DiscardTop!.Display} - {DiscardTop.AbilityName}. Использовать?",
            GamePhase.AbilityPeek => "«Подсмотреть»: выберите свою карту.",
            GamePhase.AbilitySpy => PlayerCount == 2
                ? "«Шпион»: выберите карту соперника."
                : "«Шпион»: выберите карту другого игрока.",
            GamePhase.AbilitySwapFirst => "«Обмен»: выберите свою карту.",
            GamePhase.AbilitySwapSecond => PlayerCount == 2
                ? "«Обмен»: теперь выберите карту соперника."
                : "«Обмен»: теперь выберите карту другого игрока.",
            GamePhase.Revealing => "Смотрите…",
            GamePhase.Waiting => PlayerCount == 2 ? "Ход соперника - ждём…" : "Ход другого игрока - ждём…",
            GamePhase.RoundOver => "Раунд окончен - подведите итоги.",
            GamePhase.GameOver => "Игра окончена.",
            _ => string.Empty
        };

        private static void Ensure(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
