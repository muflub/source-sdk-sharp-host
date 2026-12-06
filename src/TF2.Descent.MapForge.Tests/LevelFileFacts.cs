using TF2.Descent.MapForge;
using SourceSharp.Host.Contracts;
using SourceSharp.Host.Testing;
using SourceSharp.MapTools.Rooms;
using LevelPlan = SourceSharp.Host.Contracts.LevelPlan;

namespace TF2.Descent.MapForge.Tests;

/// <summary>
/// §9.1 Layout: <c>IGameRules.GenerateLayout</c> → <see cref="LevelPlan"/> → the <c>level.yaml</c>
/// the tools read. Fixtures under Fixtures/levels are checked in; <c>LANE_M_WRITE_FIXTURES=1</c>
/// rewrites them (and the fact still fails that run, so a rewrite is never silent).
/// </summary>
public sealed class LevelFileFacts
{
    static string Fixture(string name) => RepoFiles.Path_("src", "TF2.Descent.MapForge.Tests", "Fixtures", "levels", name);

    static void AssertFixture(string name, string actual)
    {
        var path = Fixture(name);
        if (Environment.GetEnvironmentVariable("LANE_M_WRITE_FIXTURES") == "1")
        {
            File.WriteAllText(path, actual);
            Assert.Fail($"rewrote {name}; run again without LANE_M_WRITE_FIXTURES");
        }
        Assert.True(File.Exists(path), $"fixture {name} is missing");
        Assert.Equal(File.ReadAllBytes(path), System.Text.Encoding.UTF8.GetBytes(actual));
    }

    static LevelPlan FakeRulesPlan() =>
        new FakeGameRules().GenerateLayout(new LayoutKey(Samples.Library, 3, 0, 42, Samples.RoomInfos));

    [Fact]
    public void The_sample_plan_writes_the_checked_in_level_file() =>
        AssertFixture("sample-plan.yaml", LevelFileWriter.Write(Samples.SampleLevelPlan(), Samples.Library, "x", null));

    [Fact]
    public void The_same_plan_writes_the_same_bytes()
    {
        var a = LevelFileWriter.Write(FakeRulesPlan(), Samples.Library, "x", new LevelKeys("tf2_descent-2", "tf2_descent-4"));
        var b = LevelFileWriter.Write(FakeRulesPlan(), Samples.Library, "x", new LevelKeys("tf2_descent-2", "tf2_descent-4"));
        Assert.Equal(a, b);
    }

    [Fact]
    public void A_rules_module_plan_with_transitions_writes_the_checked_in_level_file() =>
        AssertFixture("fake-rules-depth3-seed42.yaml", LevelFileWriter.Write(FakeRulesPlan(), Samples.Library, "x", new LevelKeys("tf2_descent-2", "tf2_descent-4")));

    [Fact]
    public void The_written_file_reads_back_as_the_tools_own_sample_level()
    {
        var ours = LevelYaml.Parse(LevelFileWriter.Write(Samples.SampleLevelPlan(), Samples.Library, "x", null), "x");
        var tools = LevelYaml.Parse(File.ReadAllText(Path.Combine(Samples.Rooms3x3, "levels", "rooms3x3.yaml")), "x");
        Assert.Equal(tools.Cells.Select(c => (c?.Room, c?.Rotation)), ours.Cells.Select(c => (c?.Room, c?.Rotation)));
    }

    [Fact]
    public void The_top_level_writes_up_none()
    {
        var yaml = LevelFileWriter.Write(FakeRulesPlan(), Samples.Library, "x", new LevelKeys(null, "tf2_descent-2"));
        Assert.Contains("\nup: none\n", yaml);
        Assert.Contains("\ndown_map: tf2_descent-2\n", yaml);
    }

    [Fact]
    public void A_placement_outside_the_grid_is_refused()
    {
        Assert.NotNull(LevelFileWriter.ToGrid(Samples.SampleLevelPlan(), Samples.Library, "x", null));
        var plan = Samples.SampleLevelPlan() with { Placements = [new("end", 3, 0, 0, "up")] };
        Assert.Throws<ArgumentException>(() => LevelFileWriter.ToGrid(plan, Samples.Library, "x", null));
    }

    [Fact]
    public void A_rotation_that_is_not_a_quarter_turn_is_refused()
    {
        var plan = Samples.SampleLevelPlan() with { Placements = [new("end", 0, 0, 45, "up")] };
        Assert.Throws<ArgumentException>(() => LevelFileWriter.ToGrid(plan, Samples.Library, "x", null));
    }

    static readonly IReadOnlyList<RoomInfo> Arena = [new RoomInfo("arena", ["boss_arena"], 1, 5, 5) { CellsX = 2, CellsY = 2 }];

    [Fact]
    public void A_larger_room_writes_its_anchor_and_marks_every_other_cell_it_covers()
    {
        var plan = new LevelPlan(2, 3, [new("arena", 0, 1, 90, "fill")], "arena", "arena");
        var grid = LevelFileWriter.ToGrid(plan, Samples.Library, "x", null, Arena);
        string Token(int row, int column) => grid.Cells[row * 3 + column]?.Room ?? "~";
        Assert.Equal(["~", "arena", "+", "~", "+", "+"], [Token(0, 0), Token(0, 1), Token(0, 2), Token(1, 0), Token(1, 1), Token(1, 2)]);
    }

    [Fact]
    public void A_larger_room_that_overruns_the_grid_is_refused()
    {
        var plan = new LevelPlan(2, 2, [new("arena", 0, 1, 0, "fill")], "arena", "arena");
        Assert.Throws<ArgumentException>(() => LevelFileWriter.ToGrid(plan, Samples.Library, "x", null, Arena));
    }

    [Fact]
    public void Two_rooms_in_one_cell_are_refused()
    {
        var plan = Samples.SampleLevelPlan() with { Placements = [new("end", 0, 0, 0, "up"), new("hall", 0, 0, 0, "fill")] };
        Assert.Throws<ArgumentException>(() => LevelFileWriter.ToGrid(plan, Samples.Library, "x", null));
    }

    /// <summary>FakeGameRules lays rooms in a row without looking at sockets: the tools refuse what a player cannot walk.</summary>
    [Fact]
    public async Task A_rules_module_plan_a_player_cannot_walk_is_refused_by_the_tools()
    {
        var pack = await Samples.PackCopyAsync();
        var c = new LinkedMapCompiler(new LinkSettings { Transitions = false });
        var dir = Path.Combine(Path.GetDirectoryName(pack)!, "levels");
        var ok = new SourceSharp.Host.Abstractions.LinkRequest("tf2_descent-3-ok", 3, 0, 42, Samples.Library, pack, Samples.SampleLevelPlan(), dir);
        Assert.True(new FileInfo((await c.LinkAsync(ok)).Bsp).Length > 0);
        var e = await Assert.ThrowsAsync<SourceSharp.Host.Abstractions.MapCompileFailure>(() => c.LinkAsync(ok with { MapName = "tf2_descent-3-fake", Plan = FakeRulesPlan() }));
        Assert.Contains("EveryRoomReachable", e.Message);
    }
}
