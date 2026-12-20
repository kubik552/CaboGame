namespace CaboGame.Models
{
    /// <summary>Сложность бота, которого хост сажает за стол в лобби.</summary>
    public enum BotDifficulty
    {
        Easy,
        Medium,
        Hard,
    }

    public static class BotDifficultyInfo
    {
        /// <summary>Подписи для выпадающего списка (порядок = значения enum).</summary>
        public static readonly string[] Display =
        {
            "Легко",
            "Средне",
            "Сложно",
        };

        public static string ToDisplay(BotDifficulty difficulty) =>
            (int)difficulty >= 0 && (int)difficulty < Display.Length
                ? Display[(int)difficulty]
                : Display[(int)BotDifficulty.Medium];
    }
}
