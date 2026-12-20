using System;
using System.Collections.Generic;
using System.Linq;
using CaboGame.Net;

namespace CaboGame.Models
{
    /// <summary>
    /// ИИ для мест, занятых ботами. Работает только на хосте и возвращает обычное действие
    /// игрока (PlayerAction), которое хост применяет через GameEngine.Apply — так же,
    /// как действие живого гостя.
    /// Бот не жульничает: смотрит только на свои подсмотренные карты (KnownBy[seat]),
    /// открытый сброс и карты, которые сам открывал способностью.
    /// </summary>
    public static class BotPlayer
    {
        private static readonly Random Rng = new();

        /// <summary>Сколько карт каждого значения в колоде (0 — 2, 1–12 — по 4, 13 — 2).</summary>
        private static readonly int[] DeckCounts = BuildDeckCounts();

        private static int[] BuildDeckCounts()
        {
            var counts = new int[14];
            counts[0] = 2;
            counts[13] = 2;
            for (int value = 1; value <= 12; value++) counts[value] = 4;
            return counts;
        }

        /// <summary>Действие бота в текущей фазе. null — ходить не нужно или нельзя.</summary>
        public static PlayerAction? Choose(GameEngine e, int seat, BotDifficulty diff)
        {
            if (seat < 0 || seat >= e.PlayerCount) return null;
            if (e.Phase is GamePhase.Waiting or GamePhase.RoundOver or GamePhase.GameOver) return null;
            if (e.InControlIndex != seat) return null;

            return e.Phase switch
            {
                GamePhase.SetupPeek => ChooseSetupPeek(e, seat),
                GamePhase.ChooseAction => ChooseAction(e, seat, diff),
                GamePhase.HoldingDrawn => ChooseHoldingDrawn(e, seat, diff),
                GamePhase.MustReplace => Make(PlayerAction.Kinds.Replace, WorstOwnIndex(e, seat, diff)),
                GamePhase.ChooseAbility => ChooseAbilityUse(e, seat, diff),
                GamePhase.AbilityPeek => Make(PlayerAction.Kinds.Peek, OwnUnknownIndex(e, seat, diff)),
                GamePhase.AbilitySpy => SpyAction(e, seat),
                GamePhase.AbilitySwapFirst => Make(PlayerAction.Kinds.SwapFirst, WorstOwnIndex(e, seat, diff)),
                GamePhase.AbilitySwapSecond => SwapSecondAction(e, seat, diff),
                GamePhase.Revealing => Make(PlayerAction.Kinds.CompleteReveal),
                _ => null,
            };
        }

        /// <summary>Безопасное действие на случай, если основной выбор отклонён движком.</summary>
        public static PlayerAction? Fallback(GameEngine e, int seat)
        {
            switch (e.Phase)
            {
                case GamePhase.SetupPeek: return Make(PlayerAction.Kinds.FinishSetup);
                case GamePhase.ChooseAction: return Make(PlayerAction.Kinds.DrawDeck);
                case GamePhase.HoldingDrawn: return Make(PlayerAction.Kinds.DiscardDrawn);
                case GamePhase.MustReplace: return Make(PlayerAction.Kinds.Replace, 0);
                case GamePhase.ChooseAbility: return Make(PlayerAction.Kinds.Ability, flag: false);
                case GamePhase.AbilityPeek: return Make(PlayerAction.Kinds.Peek, 0);
                case GamePhase.AbilitySpy: return Make(PlayerAction.Kinds.Spy, 0, target: e.NextSeat(seat));
                case GamePhase.AbilitySwapFirst: return Make(PlayerAction.Kinds.SwapFirst, 0);
                case GamePhase.AbilitySwapSecond: return Make(PlayerAction.Kinds.SwapSecond, 0, target: e.NextSeat(seat));
                case GamePhase.Revealing: return Make(PlayerAction.Kinds.CompleteReveal);
                default: return null;
            }
        }

        // ======================= Фазы хода =======================

        private static PlayerAction ChooseSetupPeek(GameEngine e, int seat)
        {
            var hand = e.Players[seat].Hand;
            if (e.SetupPeeksDone < GameEngine.SetupPeeks)
            {
                for (int i = 0; i < hand.Count; i++)
                    if (!hand[i].IsKnownBy(seat))
                        return Make(PlayerAction.Kinds.PeekSetup, i);
            }
            return Make(PlayerAction.Kinds.FinishSetup);
        }

        private static PlayerAction ChooseAction(GameEngine e, int seat, BotDifficulty diff)
        {
            int players = e.PlayerCount;
            double sum = HandEstimate(e, seat, diff);

            // CABO: порог зависит от числа соперников — чем их больше, тем ниже шанс, что рука лучшая.
            if (e.CaboCaller == null)
            {
                double threshold = diff switch
                {
                    BotDifficulty.Easy => 4,
                    BotDifficulty.Medium => players == 2 ? 10 : players == 3 ? 8 : 6,
                    _ => players == 2 ? 13 : players == 3 ? 10 : 8,
                };
                bool call = diff == BotDifficulty.Easy
                    ? sum <= 4 || (sum <= 8 && Rng.Next(100) < 20)
                    : sum <= threshold;
                if (call) return Make(PlayerAction.Kinds.Cabo);
            }

            // Верхняя карта сброса открыта — берём, только если она улучшает руку.
            var top = e.DiscardTop;
            if (top != null)
            {
                double worst = WorstOwnValue(e, seat, diff);
                bool take = diff switch
                {
                    BotDifficulty.Easy => top.Value == 0 || (top.Value <= 2 && Rng.Next(100) < 35),
                    BotDifficulty.Medium => top.Value == 0 || top.Value <= 2 ||
                                            (top.Value <= 5 && top.Value < worst - 1.5),
                    _ => top.Value == 0 || (top.Value <= 6 && top.Value < worst - 1.2),
                };
                if (take) return Make(PlayerAction.Kinds.TakeDiscard);
            }

            return Make(PlayerAction.Kinds.DrawDeck);
        }

        private static PlayerAction ChooseHoldingDrawn(GameEngine e, int seat, BotDifficulty diff)
        {
            int value = e.DrawnCard!.Value;
            double worst = WorstOwnValue(e, seat, diff);
            bool replace = diff switch
            {
                BotDifficulty.Easy => value <= 4 && (worst > value || Rng.Next(100) < 60),
                BotDifficulty.Medium => value < worst,
                _ => value < worst - 0.4,
            };

            return replace
                ? Make(PlayerAction.Kinds.Replace, WorstOwnIndex(e, seat, diff))
                : Make(PlayerAction.Kinds.DiscardDrawn);
        }

        private static PlayerAction ChooseAbilityUse(GameEngine e, int seat, BotDifficulty diff)
        {
            var top = e.DiscardTop;
            if (top == null) return Make(PlayerAction.Kinds.Ability, flag: false);

            bool use = top.Ability switch
            {
                CardAbility.Peek => HasUnknownOwn(e, seat),
                CardAbility.Spy => AnyUnknownOpponentCard(e, seat) != null,
                CardAbility.Swap => diff == BotDifficulty.Easy
                    ? Rng.Next(100) < 30
                    : ShouldSwap(e, seat, diff),
                _ => false,
            };
            return Make(PlayerAction.Kinds.Ability, flag: use);
        }

        private static PlayerAction SpyAction(GameEngine e, int seat)
        {
            var pick = AnyUnknownOpponentCard(e, seat);
            if (pick != null)
                return Make(PlayerAction.Kinds.Spy, pick.Value.index, target: pick.Value.owner);

            int target = RandomOpponentSeat(e, seat);
            int idx = Rng.Next(Math.Max(1, e.Players[target].Hand.Count));
            return Make(PlayerAction.Kinds.Spy, idx, target: target);
        }

        private static PlayerAction SwapSecondAction(GameEngine e, int seat, BotDifficulty diff)
        {
            if (diff != BotDifficulty.Easy)
            {
                var low = MinKnownOpponentCard(e, seat);
                if (low != null) return Make(PlayerAction.Kinds.SwapSecond, low.Value.index, target: low.Value.owner);
            }

            int target = RandomOpponentSeat(e, seat);
            int idx = Rng.Next(Math.Max(1, e.Players[target].Hand.Count));
            return Make(PlayerAction.Kinds.SwapSecond, idx, target: target);
        }

        // ======================= Оценки и выбор карт =======================

        private static PlayerAction Make(string kind, int index = -1, bool flag = false, int target = -1) =>
            new PlayerAction { K = kind, I = index, F = flag, T = target };

        /// <summary>Средняя стоимость неизвестной карты: для «Сложно» — по остатку колоды.</summary>
        private static double UnknownAverage(GameEngine e, int seat)
        {
            var seen = new int[14];
            foreach (var c in e.DiscardPile) seen[c.Value]++;
            foreach (var p in e.Players)
                foreach (var c in p.Hand)
                    if (c.IsKnownBy(seat)) seen[c.Value]++;
            if (e.DrawnCard != null) seen[e.DrawnCard.Value]++;

            int count = 0;
            long sum = 0;
            for (int v = 0; v < DeckCounts.Length; v++)
            {
                int unseen = Math.Max(0, DeckCounts[v] - Math.Min(seen[v], DeckCounts[v]));
                count += unseen;
                sum += unseen * v;
            }
            return count > 0 ? (double)sum / count : 6.5;
        }

        private static double Estimate(Card c, GameEngine e, int seat, BotDifficulty diff)
        {
            if (c.IsKnownBy(seat)) return c.Value;
            return diff == BotDifficulty.Hard ? UnknownAverage(e, seat) : 6.5;
        }

        private static double HandEstimate(GameEngine e, int seat, BotDifficulty diff) =>
            e.Players[seat].Hand.Sum(c => Estimate(c, e, seat, diff));

        private static double WorstOwnValue(GameEngine e, int seat, BotDifficulty diff) =>
            e.Players[seat].Hand.Count == 0 ? 0 : e.Players[seat].Hand.Max(c => Estimate(c, e, seat, diff));

        /// <summary>Индекс самой «тяжёлой» своей карты (при равенстве — неизвестной).</summary>
        private static int WorstOwnIndex(GameEngine e, int seat, BotDifficulty diff)
        {
            var hand = e.Players[seat].Hand;
            int best = 0;
            double bestValue = double.NegativeInfinity;
            for (int i = 0; i < hand.Count; i++)
            {
                double v = Estimate(hand[i], e, seat, diff) + (hand[i].IsKnownBy(seat) ? 0 : 0.01);
                if (v > bestValue)
                {
                    bestValue = v;
                    best = i;
                }
            }
            return best;
        }

        private static int OwnUnknownIndex(GameEngine e, int seat, BotDifficulty diff)
        {
            var hand = e.Players[seat].Hand;
            for (int i = 0; i < hand.Count; i++)
                if (!hand[i].IsKnownBy(seat)) return i;
            return WorstOwnIndex(e, seat, diff);
        }

        private static bool HasUnknownOwn(GameEngine e, int seat) =>
            e.Players[seat].Hand.Any(c => !c.IsKnownBy(seat));

        private static (int owner, int index)? AnyUnknownOpponentCard(GameEngine e, int seat)
        {
            for (int s = 0; s < e.PlayerCount; s++)
            {
                if (s == seat) continue;
                var hand = e.Players[s].Hand;
                for (int i = 0; i < hand.Count; i++)
                    if (!hand[i].IsKnownBy(seat)) return (s, i);
            }
            return null;
        }

        private static (int owner, int index, int value)? MinKnownOpponentCard(GameEngine e, int seat)
        {
            (int owner, int index, int value)? best = null;
            for (int s = 0; s < e.PlayerCount; s++)
            {
                if (s == seat) continue;
                var hand = e.Players[s].Hand;
                for (int i = 0; i < hand.Count; i++)
                {
                    if (!hand[i].IsKnownBy(seat)) continue;
                    if (best == null || hand[i].Value < best.Value.value) best = (s, i, hand[i].Value);
                }
            }
            return best;
        }

        /// <summary>Обмен выгоден, если отдать свою тяжёлую карту и забрать подсмотренную лёгкую у соперника.</summary>
        private static bool ShouldSwap(GameEngine e, int seat, BotDifficulty diff)
        {
            int? ownHigh = null;
            foreach (var c in e.Players[seat].Hand)
                if (c.IsKnownBy(seat) && (ownHigh == null || c.Value > ownHigh)) ownHigh = c.Value;

            var low = MinKnownOpponentCard(e, seat);
            if (ownHigh == null || low == null) return false;

            int gain = ownHigh.Value - low.Value.value;
            return gain >= (diff == BotDifficulty.Hard ? 2 : 4);
        }

        private static int RandomOpponentSeat(GameEngine e, int seat)
        {
            var others = Enumerable.Range(0, e.PlayerCount).Where(s => s != seat).ToList();
            return others[Rng.Next(others.Count)];
        }
    }
}
