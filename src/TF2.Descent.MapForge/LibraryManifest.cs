using System.Text.Json;
using System.Text.Json.Serialization;
using SourceSharp.Host.Contracts;

namespace TF2.Descent.MapForge;

/// <summary>
/// <c>library.json</c> (plan §9.1, TF2 plan 6a): what the game knows about a library's rooms
/// that the map tools do not. One entry per room of the VMF, by the room's name.
/// </summary>
/// <example>
/// { "mod": "tf2_descent", "library": "crypt",
///   "rooms": { "entry": { "tags": ["start"], "weight": 1, "depths": [1, 15], "markers": ["spawn"] } } }
/// </example>
public sealed class LibraryManifest
{
    /// <summary>The game's room tags (§9.1). Anything else is refused by lint.</summary>
    public static readonly IReadOnlyList<string> KnownTags = ["start", "stairs", "boss_arena", "treasure", "corridor", "junction", "shrine"];

    /// <summary>Depths that end in a boss (TF2 plan D13): each needs a <c>boss_arena</c> room.</summary>
    public static readonly IReadOnlyList<int> BossDepths = [5, 10, 15];

    [JsonPropertyName("mod")] public string Mod { get; set; } = "";
    [JsonPropertyName("library")] public string Library { get; set; } = "";
    [JsonPropertyName("rooms")] public Dictionary<string, RoomEntry> Rooms { get; set; } = [];

    public sealed class RoomEntry
    {
        [JsonPropertyName("tags")] public List<string> Tags { get; set; } = [];
        [JsonPropertyName("weight")] public int Weight { get; set; } = 1;
        /// <summary>[min, max], inclusive.</summary>
        [JsonPropertyName("depths")] public int[] Depths { get; set; } = [1, 99];
        /// <summary>R19: the room needs a jump to cross, or has a low ceiling.</summary>
        [JsonPropertyName("jump")] public bool Jump { get; set; }
        [JsonPropertyName("low")] public bool Low { get; set; }
        /// <summary>Spawn and furniture markers the game reads: an entity's classname, targetname or <c>info_poi</c> type in the room.</summary>
        [JsonPropertyName("markers")] public List<string> Markers { get; set; } = [];

        /// <summary>The walls the room opens on (<c>north</c>, <c>east</c>, <c>south</c>, <c>west</c>): a one-cell room's sockets when it lists none.</summary>
        [JsonPropertyName("doors")] public List<string>? Doors { get; set; }
        /// <summary>The cells a larger room covers along each side (a square footprint); 1 for a room of one cell.</summary>
        [JsonPropertyName("cells")] public int Cells { get; set; } = 1;
        /// <summary>The room's sockets by the tools' names (<c>east</c>, or <c>east1</c> in a larger room); overrides <see cref="Doors"/>. A larger room's sockets come only from here.</summary>
        [JsonPropertyName("sockets")] public List<string>? Sockets { get; set; }

        [JsonIgnore] public int MinDepth => Depths.Length > 0 ? Depths[0] : 1;
        [JsonIgnore] public int MaxDepth => Depths.Length > 1 ? Depths[1] : MinDepth;
    }

    static readonly JsonSerializerOptions Options = new() { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Parses the text; throws <see cref="InvalidDataException"/> with the parser's position.</summary>
    public static LibraryManifest Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<LibraryManifest>(json, Options) ?? throw new InvalidDataException("library.json is empty");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"library.json: {e.Message}", e);
        }
    }

    /// <summary>
    /// The rooms as the rules module's layout wants them (<see cref="LayoutKey.Rooms"/>), in name order,
    /// with their footprints and door sockets (contract 1.4, <see cref="SocketsOf"/>). Throws
    /// <see cref="InvalidDataException"/> naming a room whose sockets do not read.
    /// </summary>
    public IReadOnlyList<RoomInfo> RoomInfos() =>
        Rooms.OrderBy(r => r.Key, StringComparer.Ordinal)
            .Select(r => new RoomInfo(r.Key, [.. r.Value.Tags], r.Value.Weight, r.Value.MinDepth, r.Value.MaxDepth)
            {
                CellsX = r.Value.Cells,
                CellsY = r.Value.Cells,
                Sockets = SocketsOf(r.Key, r.Value),
            })
            .ToList();

    static readonly string[] SideNames = ["north", "east", "south", "west"];

    /// <summary>
    /// A room's door sockets: its <c>sockets</c> by name when it lists them, else one on each of a
    /// one-cell room's <c>doors</c>, else null: a library.json written before sockets were read, or a
    /// larger room that lists only its doors, which do not say which cell edges open (an arena opens on
    /// some); the rules then read the room's name. Throws <see cref="InvalidDataException"/> naming the
    /// room and the socket for a name that is not a wall (and, in a larger room, a cell edge along it),
    /// a door that is not a wall, or a footprint below 1.
    /// </summary>
    public static IReadOnlyList<DoorSocket>? SocketsOf(string room, RoomEntry e)
    {
        if (e.Cells < 1) throw new InvalidDataException($"room '{room}': cells {e.Cells} is below 1");
        if (e.Sockets is { } named)
            return [.. named.Select(n => ParseSocket(room, n, e.Cells))];
        if (e.Doors is not { } doors) return null;
        var sockets = new List<DoorSocket>();
        foreach (var d in doors)
        {
            var side = Array.IndexOf(SideNames, d);
            if (side < 0) throw new InvalidDataException($"room '{room}': door '{d}' is not one of {string.Join(", ", SideNames)}");
            sockets.Add(new DoorSocket((RoomSide)side, 0));
        }
        return e.Cells == 1 ? sockets : null;
    }

    static DoorSocket ParseSocket(string room, string name, int cells)
    {
        var digits = name.Length;
        while (digits > 0 && char.IsAsciiDigit(name[digits - 1])) digits--;
        var side = Array.IndexOf(SideNames, name[..digits]);
        var number = name[digits..];
        var offset = 0;
        var ok = side >= 0 && (cells == 1
            ? number.Length == 0
            : number.Length > 0 && (number.Length == 1 || number[0] != '0')
              && int.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out offset) && offset < cells);
        if (!ok)
            throw new InvalidDataException(cells == 1
                ? $"room '{room}': socket '{name}' is not one of {string.Join(", ", SideNames)}"
                : $"room '{room}': socket '{name}' is not a wall followed by a cell edge 0 to {cells - 1}");
        return new DoorSocket((RoomSide)side, offset);
    }

    /// <summary>The rooms tagged <paramref name="tag"/>.</summary>
    public IEnumerable<string> Tagged(string tag) => Rooms.Where(r => r.Value.Tags.Contains(tag)).Select(r => r.Key);
}
