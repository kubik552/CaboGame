using System.Collections.Generic;
using System.Linq;

namespace CaboGame.Models
{
    public class Player
    {
        public string Name { get; }
        public List<Card> Hand { get; } = new List<Card>();

        /// <summary>Общий счёт за игру (все раунды).</summary>
        public int TotalScore { get; set; }

        /// <summary>Использовано ли право «сброса до 50» при ровно 100 очках (не чаще раза за игру).</summary>
        public bool UsedScoreReset { get; set; }

        public Player(string name) => Name = name;

        /// <summary>Сумма очков карт на руке (0 — лучший результат).</summary>
        public int HandValue => Hand.Sum(c => c.Value);

        /// <summary>«Камикадзе»: ровно две 12 и две 13.</summary>
        public bool IsKamikaze => Deck.IsKamikazeHand(Hand);
    }
}
