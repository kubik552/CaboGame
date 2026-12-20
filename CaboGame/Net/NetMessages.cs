using System.Text.Json;
using System.Text.Json.Serialization;

namespace CaboGame.Net;

/// <summary>Типы пакетов протокола Cabo LAN.</summary>
public enum PacketKind : byte
{
    /// <summary>Клиент → хост: приветствие, имя и версия протокола.</summary>
    Hello = 1,

    /// <summary>Хост → клиент: присвоено место за столом, состав игроков.</summary>
    Welcome = 2,

    /// <summary>Хост → клиент: партия началась, идёт первый ход.</summary>
    StartGame = 3,

    /// <summary>Клиент → хост: действие игрока (взять, сбросить, CABO…).</summary>
    Action = 4,

    /// <summary>Хост → клиент: новое состояние стола.</summary>
    State = 5,

    /// <summary>Кто-то покидает стол.</summary>
    Leave = 6,

    /// <summary>Хост → клиент: сообщение об ошибке.</summary>
    Error = 7,

    /// <summary>Проверка живости соединения.</summary>
    Ping = 8,
    Pong = 9,
}

/// <summary>Сетевой конверт: тип пакета + его JSON-полезная нагрузка.</summary>
public sealed class Packet
{
    /// <summary>Версия протокола. Клиент с другой версией отклоняется.</summary>
    public const int ProtocolVersion = 1;

    /// <summary>Максимальный размер полезной нагрузки (1 МБ).</summary>
    public const int MaxPayloadSize = 1 << 20;

    public PacketKind Kind { get; set; }

    public string Json { get; set; } = string.Empty;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    /// <summary>Собрать пакет с полезной нагрузкой любого типа.</summary>
    public static Packet For<T>(PacketKind kind, T payload) => new()
    {
        Kind = kind,
        Json = JsonSerializer.Serialize(payload, JsonOptions),
    };

    /// <summary>Прочитать полезную нагрузку как указанный тип.</summary>
    public T? Payload<T>() => string.IsNullOrEmpty(Json)
        ? default
        : JsonSerializer.Deserialize<T>(Json, JsonOptions);

    public static Packet Error(string text) => For(PacketKind.Error, new ErrorMsg { Text = text });
}

// ======================= Сообщения протокола =======================

/// <summary>Клиент → хост при подключении.</summary>
public sealed class HelloMsg
{
    public int Version { get; set; } = Packet.ProtocolVersion;
    public string Name { get; set; } = "Игрок";
}

/// <summary>Хост → клиент: твоё место за столом.</summary>
public sealed class WelcomeMsg
{
    /// <summary>Номер места подключившегося игрока (0 — хост, 1 — гость).</summary>
    public int Seat { get; set; }

    /// <summary>Имена игроков по местам (пустая строка — свободное место).</summary>
    public string[] Names { get; set; } = Array.Empty<string>();

    /// <summary>Какое место занято ботом (индекс = место в Names). Пустой массив — данных нет.</summary>
    public bool[] Bots { get; set; } = Array.Empty<bool>();
}

/// <summary>Хост → клиент: состояние партии. State — сериализованный стол.</summary>
public sealed class StateMsg
{
    public string State { get; set; } = string.Empty;

    /// <summary>Для какого места предназначено состояние (для скрытия чужих знаний).</summary>
    public int ForSeat { get; set; }
}

/// <summary>Хост → гость: партия началась, состав игроков по местам.</summary>
public sealed class StartGameMsg
{
    /// <summary>Имена игроков по местам (сжатый состав, без свободных мест).</summary>
    public string[] Names { get; set; } = Array.Empty<string>();

    /// <summary>Место адресата в укомплектованном составе; -1 — определить по имени.</summary>
    public int Seat { get; set; } = -1;
}

/// <summary>Клиент → хост: действие игрока (D — сериализованный объект действия).</summary>
public sealed class ActionMsg
{
    public int Seat { get; set; }
    public string D { get; set; } = string.Empty;
}

/// <summary>Хост → клиент: текст ошибки.</summary>
public sealed class ErrorMsg
{
    public string Text { get; set; } = string.Empty;
}
