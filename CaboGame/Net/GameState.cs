namespace CaboGame.Net;

/// <summary>
/// Снимок состояния партии для одного зрителя (дляSeat маскирует чужие тайны).
/// Сериализуется в StateMsg и импортируется в «теневой» GameEngine окна.
/// </summary>
public sealed class GameStateDto
{
    /// <summary>Для какого места собрано состояние (0/1).</summary>
    public int ForSeat { get; set; }

    public int Round { get; set; }
    public int Current { get; set; }
    public int StartingPlayer { get; set; }
    public int SetupPlayer { get; set; }
    public int SetupPeeksDone { get; set; }

    /// <summary>Имя GamePhase; для не-своей фазы — «Waiting» (ход соперника).</summary>
    public string Phase { get; set; } = "";

    public bool FinalTurn { get; set; }
    public bool SelectingSet { get; set; }
    public bool MatchFailed { get; set; }

    /// <summary>Кто позвал CABO; -1 — ещё никто.</summary>
    public int CaboCaller { get; set; } = -1;

    public int ControlStamp { get; set; }

    public string LastMessage { get; set; } = "";
    public string StatusText { get; set; } = "";

    public int DrawPileCount { get; set; }

    /// <summary>Вся стопка сброса (карты на столе открыты — это публичная информация).</summary>
    public CardDto[] Discard { get; set; } = Array.Empty<CardDto>();

    /// <summary>Взятая карта — только если зрителю сейчас «за пультом», иначе null.</summary>
    public CardDto? Drawn { get; set; }

    /// <summary>Карта способности Peek/Spy — только для «за пультом».</summary>
    public CardDto? Reveal { get; set; }

    public PlayerStateDto[] Players { get; set; } = Array.Empty<PlayerStateDto>();

    /// <summary>Выбранные карты набора — индексы в руке текущего игрока.</summary>
    public int[] MatchSelection { get; set; } = Array.Empty<int>();

    public RoundResultDto? Result { get; set; }
}

/// <summary>Карта в снимке состояния.</summary>
public sealed class CardDto
{
    public int V { get; set; }
    public string S { get; set; } = "";

    /// <summary>Кому «известно» содержимое с точки зрения зрителя: все ячейки равны
    /// KnownBy[forSeat] — зрителю видны только его собственные знания.</summary>
    public bool[] K { get; set; } = new bool[4];

    /// <summary>Позиция карты в руке игрока — идентификатор для действий по индексу.</summary>
    public int Idx { get; set; } = -1;

    public static CardDto From(CaboGame.Models.Card card, int forSeat, int index = -1)
    {
        bool known = forSeat >= 0 && forSeat < card.KnownBy.Length && card.KnownBy[forSeat];
        var k = new bool[4];
        Array.Fill(k, known);
        return new CardDto { V = card.Value, S = card.Suit, K = k, Idx = index };
    }
}

/// <summary>Рука игрока в снимке состояния.</summary>
public sealed class PlayerStateDto
{
    public string Name { get; set; } = "";
    public int TotalScore { get; set; }
    public bool UsedScoreReset { get; set; }
    public CardDto[] Hand { get; set; } = Array.Empty<CardDto>();
}

/// <summary>Итоги раунда в снимке состояния.</summary>
public sealed class RoundResultDto
{
    public int[] SumOfCards { get; set; } = Array.Empty<int>();
    public int[] RoundScores { get; set; } = Array.Empty<int>();
    public int[] TotalsAfter { get; set; } = Array.Empty<int>();
    public string[] Notes { get; set; } = Array.Empty<string>();
    public int RoundWinner { get; set; } = -1;
    public bool GameOver { get; set; }
    public int GameWinner { get; set; } = -1;
}

/// <summary>
/// Действие игрока в каноническом виде: хост применяет его к авторитетному движку.
/// I — индекс карты (для spy/swapSecond — в руке выбранного соперника, иначе в своей).
/// T — место выбранного соперника (для spy/swapSecond; -1 — не задано).
/// </summary>
public sealed class PlayerAction
{
    public static class Kinds
    {
        public const string PeekSetup = "peekSetup";
        public const string FinishSetup = "finishSetup";
        public const string DrawDeck = "drawDeck";
        public const string TakeDiscard = "takeDiscard";
        public const string DiscardDrawn = "discardDrawn";
        public const string Replace = "replace";
        public const string SetToggle = "setToggle";
        public const string SetMatch = "setMatch";
        public const string SetConfirm = "setConfirm";
        public const string Ability = "ability";
        public const string Peek = "peek";
        public const string Spy = "spy";
        public const string SwapFirst = "swapFirst";
        public const string SwapSecond = "swapSecond";
        public const string CompleteReveal = "completeReveal";
        public const string Cabo = "cabo";
        public const string NextRound = "nextRound";
        public const string NewGame = "newGame";
    }

    public string K { get; set; } = "";
    public int I { get; set; } = -1;
    public bool F { get; set; }

    /// <summary>Место соперника-владельца карты (spy/swapSecond); -1 — сосед по кругу.</summary>
    public int T { get; set; } = -1;
}
