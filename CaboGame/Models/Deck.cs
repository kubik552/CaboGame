using System;
using System.Collections.Generic;
using System.Linq;

namespace CaboGame.Models
{
    /// <summary>
    /// Классическая колода Cabo: 52 карты.
    /// 0 — две карты, 1–12 — по четыре (по одной каждой масти), 13 — две карты.
    /// </summary>
    public class Deck
    {
        private static readonly string[] Suits = { "♥", "♦", "♠", "♣" };
        private readonly List<Card> _cards = new List<Card>();
        private readonly Random _random = new Random();

        public Deck(bool shuffle = true)
        {
            _cards.Add(new Card(0, "♥"));
            _cards.Add(new Card(0, "♠"));

            for (int value = 1; value <= 12; value++)
                foreach (var suit in Suits)
                    _cards.Add(new Card(value, suit));

            _cards.Add(new Card(13, "♦"));
            _cards.Add(new Card(13, "♣"));

            if (shuffle) Shuffle();
        }

        /// <summary>Перемешать Фишера–Йетса.</summary>
        public void Shuffle()
        {
            for (int i = _cards.Count - 1; i > 0; i--)
            {
                int j = _random.Next(i + 1);
                (_cards[i], _cards[j]) = (_cards[j], _cards[i]);
            }
        }

        /// <summary>Взять верхнюю карту (или null, если колода пуста).</summary>
        public Card? Draw()
        {
            if (_cards.Count == 0) return null;
            var card = _cards[^1];
            _cards.RemoveAt(_cards.Count - 1);
            return card;
        }

        /// <summary>Добавить карты и перемешать (используется при пересдаче сброса).</summary>
        public void Refill(IEnumerable<Card> cards, bool shuffle = true)
        {
            _cards.AddRange(cards);
            if (shuffle) Shuffle();
        }

        public int Count => _cards.Count;

        public static bool IsKamikazeHand(IEnumerable<Card> hand)
        {
            var values = hand.Select(c => c.Value).OrderBy(v => v).ToArray();
            return values.Length == 4 &&
                   values[0] == 12 && values[1] == 12 &&
                   values[2] == 13 && values[3] == 13;
        }
    }
}
