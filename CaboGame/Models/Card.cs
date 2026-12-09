namespace CaboGame.Models
{
    /// <summary>Способность "карт выбора" (7–12).</summary>
    public enum CardAbility { None, Peek, Spy, Swap }

    /// <summary>
    /// Карта колоды Cabo. Значения 0–13 (0 — лучшая, 13 — худшая).
    /// Способности: 7–8 «подсмотреть», 9–10 «шпион», 11–12 «обмен».
    /// </summary>
    public class Card
    {
        public int Value { get; }
        public string Suit { get; }

        /// <summary>Максимум игроков за столом.</summary>
        public const int MaxKnown = 4;

        /// <summary>Кому известно содержимое карты (индекс = номер игрока за столом 0..3).</summary>
        public bool[] KnownBy { get; } = new bool[MaxKnown];

        public Card(int value, string suit)
        {
            Value = value;
            Suit = suit;
        }

        public bool IsKnownBy(int playerIndex) =>
            playerIndex >= 0 && playerIndex < KnownBy.Length && KnownBy[playerIndex];

        public void RevealTo(int playerIndex)
        {
            if (playerIndex >= 0 && playerIndex < KnownBy.Length) KnownBy[playerIndex] = true;
        }

        public void RevealToAll() => Array.Fill(KnownBy, true);

        public bool IsRed => Suit == "♥" || Suit == "♦";

        public CardAbility Ability => Value switch
        {
            7 or 8 => CardAbility.Peek,
            9 or 10 => CardAbility.Spy,
            11 or 12 => CardAbility.Swap,
            _ => CardAbility.None
        };

        /// <summary>Карта выбора: способность срабатывает только при сбросе сразу после взятия из колоды.</summary>
        public bool IsChoiceCard => Ability != CardAbility.None;

        public string Display => $"{Value}{Suit}";

        public string AbilityName => Ability switch
        {
            CardAbility.Peek => "Подсмотреть (Peek): взгляните на одну из своих карт",
            CardAbility.Spy => "Шпион (Spy): взгляните на карту соперника",
            CardAbility.Swap => "Обмен (Swap): поменяйтесь картой с соперником, не глядя",
            _ => string.Empty
        };

        public override string ToString() => Display;
    }
}
