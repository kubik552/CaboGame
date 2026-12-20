using System;
using System.Collections.Generic;
using System.Linq;
using CaboGame.Net;

namespace CaboGame.Models
{
    public sealed partial class GameEngine
    {
        // ======================= Сетевая синхронизация =======================
        // Экспорт: хост собирает снимок отдельно для каждого места (маска тайн).
        // Импорт: окно строит по снимку «теневой» движок только для рендера.

        /// <summary>Собрать состояние для зрителя с местом forSeat.</summary>
        public GameStateDto Export(int forSeat)
        {
            bool viewerControls = InControlIndex == forSeat;
            bool showAsIs = Phase is GamePhase.RoundOver or GamePhase.GameOver;
            bool masked = !viewerControls && !showAsIs;

            // Статус и сообщение - от реальной фазы; зрителю «не за пультом» они не показывают чужих тайн.
            string status = masked
                ? (PlayerCount == 2 ? "Ход соперника - ждём…" : "Ход другого игрока - ждём…")
                : StatusText;
            string message = (viewerControls || showAsIs || MatchFailed) ? LastMessage : string.Empty;

            var dto = new GameStateDto
            {
                ForSeat = forSeat,
                Round = RoundNumber,
                // Замаскированному зрителю показываем, чей сейчас контроль (в стартовом просмотре
                // это SetupPlayer, а не Current) - иначе бейдж и шапка называют не того игрока.
                Current = masked ? InControlIndex : Current,
                StartingPlayer = StartingPlayer,
                SetupPlayer = SetupPlayer,
                SetupPeeksDone = SetupPeeksDone,
                Phase = masked ? GamePhase.Waiting.ToString() : Phase.ToString(),
                FinalTurn = FinalTurn,
                SelectingSet = SelectingSet,
                MatchFailed = MatchFailed,
                CaboCaller = CaboCaller ?? -1,
                ControlStamp = ControlStamp,
                LastMessage = message,
                StatusText = status,
                DrawPileCount = _deck.Count,
                Discard = _discard.Select(c => CardDto.From(c, forSeat)).ToArray(),
                // Чужие тайны: взятая и показываемая карта - только «за пультом» зрителю.
                Drawn = viewerControls && DrawnCard != null ? CardDto.From(DrawnCard, forSeat) : null,
                Reveal = viewerControls && RevealCard != null ? CardDto.From(RevealCard, forSeat) : null,
                Players = Players.Select(p => ExportPlayer(p, forSeat)).ToArray(),
                MatchSelection = viewerControls
                    ? MatchSelection.Select(c => Players[Current].Hand.IndexOf(c)).Where(i => i >= 0).ToArray()
                    : Array.Empty<int>(),
                Result = LastResult == null ? null : new RoundResultDto
                {
                    SumOfCards = LastResult.SumOfCards.ToArray(),
                    RoundScores = LastResult.RoundScores.ToArray(),
                    TotalsAfter = LastResult.TotalsAfter.ToArray(),
                    Notes = LastResult.Notes.ToArray(),
                    RoundWinner = LastResult.RoundWinner,
                    GameOver = LastResult.GameOver,
                    GameWinner = LastResult.GameWinner,
                },
            };
            return dto;
        }

        private static PlayerStateDto ExportPlayer(Player p, int forSeat) => new()
        {
            Name = p.Name,
            TotalScore = p.TotalScore,
            UsedScoreReset = p.UsedScoreReset,
            Hand = p.Hand.Select((c, i) => CardDto.From(c, forSeat, i)).ToArray(),
        };

        /// <summary>
        /// Принять снимок состояния (сторона гостя: теневой движок для рендера).
        /// Игровая логика по этому движку не выполняется - только отображение.
        /// </summary>
        public void ImportState(GameStateDto s)
        {
            RoundNumber = s.Round;
            Current = s.Current;
            StartingPlayer = s.StartingPlayer;
            SetupPlayer = s.SetupPlayer;
            SetupPeeksDone = s.SetupPeeksDone;
            Phase = Enum.TryParse(s.Phase, out GamePhase phase) ? phase : GamePhase.Waiting;
            FinalTurn = s.FinalTurn;
            SelectingSet = s.SelectingSet;
            MatchFailed = s.MatchFailed;
            CaboCaller = s.CaboCaller < 0 ? null : s.CaboCaller;
            ControlStamp = s.ControlStamp;
            LastMessage = s.LastMessage;

            for (int i = 0; i < s.Players.Length && i < Players.Length; i++)
            {
                PlayerStateDto ps = s.Players[i];
                var p = Players[i];
                p.TotalScore = ps.TotalScore;
                p.UsedScoreReset = ps.UsedScoreReset;
                p.Hand.Clear();
                foreach (CardDto cd in ps.Hand)
                    p.Hand.Add(ImportCard(cd)!);
            }

            // Колода гостя существует только ради счётчика «Колода: N».
            _deck = new Deck(shuffle: false);
            while (_deck.Count > s.DrawPileCount) _deck.Draw();

            _discard.Clear();
            foreach (CardDto cd in s.Discard)
                _discard.Add(ImportCard(cd)!);

            DrawnCard = ImportCard(s.Drawn);
            RevealCard = ImportCard(s.Reveal);
            _swapPending = null;

            MatchSelection.Clear();
            var hand = Players[Current].Hand;
            foreach (int idx in s.MatchSelection)
                if (idx >= 0 && idx < hand.Count) MatchSelection.Add(hand[idx]);

            LastResult = s.Result == null ? null : new RoundResult
            {
                SumOfCards = s.Result.SumOfCards,
                RoundScores = s.Result.RoundScores,
                TotalsAfter = s.Result.TotalsAfter,
                Notes = new List<string>(s.Result.Notes),
                RoundWinner = s.Result.RoundWinner,
                GameOver = s.Result.GameOver,
                GameWinner = s.Result.GameWinner,
            };
        }

        private static Card? ImportCard(CardDto? cd)
        {
            if (cd == null) return null;
            var card = new Card(cd.V);
            for (int i = 0; i < cd.K.Length && i < card.KnownBy.Length; i++)
                card.KnownBy[i] = cd.K[i];
            return card;
        }

        // ======================= Применение действий (сторона хоста) =======================

        /// <summary>
        /// Применить действие игрока с местом seat к авторитетной движку.
        /// Неверная фаза, чужой ход или индекс - InvalidOperationException (текст для игрока).
        /// </summary>
        public void Apply(PlayerAction a, int seat)
        {
            Ensure(seat >= 0 && seat < Players.Length, "Неизвестное место за столом.");

            switch (a.K)
            {
                // Начать заново может любой участник стола - очередь хода тут ни при чём.
                case PlayerAction.Kinds.NextRound:
                case PlayerAction.Kinds.NewGame:
                    break;

                default:
                    Ensure(seat == InControlIndex, "Сейчас не ваш ход.");
                    break;
            }

            switch (a.K)
            {
                case PlayerAction.Kinds.PeekSetup: PeekSetupCard(HandCard(seat, a.I)); break;
                case PlayerAction.Kinds.FinishSetup: FinishSetupPeek(); break;
                case PlayerAction.Kinds.DrawDeck: DrawFromDeck(); break;
                case PlayerAction.Kinds.TakeDiscard: TakeFromDiscard(); break;
                case PlayerAction.Kinds.DiscardDrawn: DiscardDrawnCard(); break;
                case PlayerAction.Kinds.Replace: ReplaceWithOwnCard(HandCard(seat, a.I)); break;
                case PlayerAction.Kinds.SetToggle: ClearMatchSelection(); break;
                case PlayerAction.Kinds.SetSingle: SelectSingleMatchCard(HandCard(seat, a.I)); break;
                case PlayerAction.Kinds.SetMatch: ToggleMatchCard(HandCard(seat, a.I)); break;
                case PlayerAction.Kinds.SetConfirm: ConfirmSetExchange(); break;
                case PlayerAction.Kinds.Ability: ResolveAbilityChoice(a.F); break;
                case PlayerAction.Kinds.Peek: UsePeek(HandCard(seat, a.I)); break;
                case PlayerAction.Kinds.Spy: UseSpy(HandCard(TargetSeat(a, seat), a.I)); break;
                case PlayerAction.Kinds.SwapFirst: SelectSwapFirst(HandCard(seat, a.I)); break;
                case PlayerAction.Kinds.SwapSecond: SelectSwapSecond(HandCard(TargetSeat(a, seat), a.I)); break;
                case PlayerAction.Kinds.CompleteReveal: CompleteReveal(); break;
                case PlayerAction.Kinds.Cabo: CallCabo(); break;
                case PlayerAction.Kinds.NextRound: StartNextRound(LastResult?.RoundWinner ?? 0); break;
                case PlayerAction.Kinds.NewGame: NewGame(); break;
                default: throw new InvalidOperationException($"Неизвестное действие: {a.K}");
            }
        }

        /// <summary>Место чужой карты в действии: явное T иначе сосед по кругу.</summary>
        private int TargetSeat(PlayerAction a, int seat) =>
            a.T >= 0 && a.T < Players.Length && a.T != seat ? a.T : NextSeat(seat);

        private Card HandCard(int seat, int index)
        {
            var hand = Players[seat].Hand;
            if (index < 0 || index >= hand.Count)
                throw new InvalidOperationException("Карта не найдена в руке игрока.");
            return hand[index];
        }
    }
}
