using SourceSharp.Host.Contracts;

namespace TF2.Descent.MapForge.Tests;

/// <summary>
/// Contract 1.4 (descent X2): <see cref="LibraryManifest.RoomInfos"/> carries each room's footprint and
/// door sockets from library.json: its named <c>sockets</c>, else a one-cell room's <c>doors</c>, else
/// none (a library.json from before, or a larger room's bare doors: the rules read the room's name).
/// </summary>
public sealed class LibrarySocketFacts
{
    static RoomInfo Only(string entry) =>
        Assert.Single(LibraryManifest.Parse($$"""{ "mod": "tf2_descent", "library": "x", "rooms": { "r": {{entry}} } }""").RoomInfos());

    [Fact]
    public void A_one_cell_rooms_doors_are_one_socket_a_wall()
    {
        var r = Only("""{ "tags": [], "doors": ["east", "west"] }""");
        Assert.Equal([new DoorSocket(RoomSide.East, 0), new DoorSocket(RoomSide.West, 0)], r.Sockets!);
        Assert.Equal((1, 1), (r.CellsX, r.CellsY));
    }

    [Fact]
    public void A_larger_rooms_named_sockets_carry_their_cell_edges()
    {
        var r = Only("""{ "tags": [], "doors": ["north"], "cells": 3, "sockets": ["north0", "north1", "north2"] }""");
        Assert.Equal([new DoorSocket(RoomSide.North, 0), new DoorSocket(RoomSide.North, 1), new DoorSocket(RoomSide.North, 2)], r.Sockets!);
        Assert.Equal((3, 3), (r.CellsX, r.CellsY));
    }

    [Fact]
    public void A_larger_room_that_lists_only_its_doors_has_no_sockets()
    {
        // An arena's doors are the walls it opens on somewhere: which cell edges is the name's to say.
        Assert.NotNull(Only("""{ "tags": [], "doors": ["east", "west"] }""").Sockets);
        var r = Only("""{ "tags": [], "doors": ["east", "west"], "cells": 3 }""");
        Assert.Null(r.Sockets);
        Assert.Equal((3, 3), (r.CellsX, r.CellsY));
    }

    [Fact]
    public void Named_sockets_stand_in_for_the_doors()
    {
        var r = Only("""{ "tags": [], "doors": ["north", "east", "south", "west"], "cells": 3, "sockets": ["east1", "west1"] }""");
        Assert.Equal([new DoorSocket(RoomSide.East, 1), new DoorSocket(RoomSide.West, 1)], r.Sockets!);
    }

    [Fact]
    public void A_room_with_neither_doors_nor_sockets_has_no_sockets() =>
        Assert.Null(Only("""{ "tags": ["corridor"] }""").Sockets);

    [Fact]
    public void A_socket_past_the_rooms_cells_is_refused_naming_it()
    {
        Assert.NotNull(Only("""{ "tags": [], "cells": 2, "sockets": ["east1"] }""").Sockets);
        var e = Assert.Throws<InvalidDataException>(() => Only("""{ "tags": [], "cells": 2, "sockets": ["east2"] }"""));
        Assert.Contains("'east2'", e.Message);
    }

    [Fact]
    public void A_numbered_socket_in_a_one_cell_room_is_refused() =>
        Assert.Throws<InvalidDataException>(() => Only("""{ "tags": [], "sockets": ["east0"] }"""));

    [Fact]
    public void A_door_that_is_not_a_wall_is_refused() =>
        Assert.Throws<InvalidDataException>(() => Only("""{ "tags": [], "doors": ["up"] }"""));
}
