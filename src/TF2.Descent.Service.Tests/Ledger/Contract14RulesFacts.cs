using TF2.Descent.Service.Ledger;
using Microsoft.Extensions.Options;
using SourceSharp.Host.Abstractions;
using SourceSharp.Host.Contracts;
using SourceSharp.Host.Testing;

namespace TF2.Descent.Service.Tests.Ledger;

/// <summary>
/// Contract 1.4 (descent X1): the kill roll takes the rolling character's sheet. The ledger replays
/// a reveal, a fallback mint and a kill's pile with the sheet of the character the roll is for; a
/// module built on 1.0 to 1.3 is asked its own roll through the default.
/// </summary>
public class Contract14RulesFacts
{
    /// <summary>The level from which <see cref="FindRules"/> drops every kill at tier 0: a stand-in for a magic find.</summary>
    const int LuckyLevel = 50;

    /// <summary>A 1.0 module plus the 1.4 roll: a lucky sheet always drops tier 0; every sheet asked is recorded by name.</summary>
    sealed class FindRules(FakeGameRules f) : Contract10Rules(f), IGameRules
    {
        public List<string> Asked { get; } = [];

        KillRoll IGameRules.KillRoll(ulong instanceSeed, uint killSeq, string robotTemplate, int depth, int partySize, CharacterSheet roller)
        {
            var sheet = FakeGameRules.SheetCodec.Read(roller);
            Asked.Add(sheet.Name);
            var roll = Fake.KillRoll(instanceSeed, killSeq, robotTemplate, depth, partySize);
            return sheet.Level >= LuckyLevel ? roll with { Drop = true, Tier = 0 } : roll;
        }
    }

    static async Task<(LedgerHarness H, FindRules Rules, DescentLedger Ledger)> With14Rules()
    {
        var h = await LedgerHarness.Create();
        var rules = new FindRules(h.Rules);
        return (h, rules, new DescentLedger(new SingleRulesProvider(rules), Options.Create(h.Options)));
    }

    static async Task<string> LeasedHero(LedgerHarness h, string name, int level)
    {
        var ch = await h.Character(name: name, level: level);
        await h.Lease(ch, h.Level);
        return ch;
    }

    [Fact]
    public async Task A_reveal_replays_the_roll_with_the_revealers_sheet()
    {
        var (h, rules, ledger) = await With14Rules();
        await using var _ = h;
        var ch = await LeasedHero(h, "Lucky", LuckyLevel);
        var reserve = await h.W(tx => ledger.TakeReserve(tx, h.Level, ch, h.Token(ch), [(0, 1)], h.Req()));
        var noDrop = h.KillFor(h.Level, -1); // the 1.0 roll drops nothing here; the lucky sheet's roll drops tier 0
        var (item, _) = await h.W(tx => ledger.Reveal(tx, h.Level, ch, h.Token(ch), reserve[0].Id, noDrop, "heavy", [], h.Req()));
        Assert.Equal(OwnerKind.World, item.OwnerKind);
        Assert.Equal(["Lucky"], rules.Asked);
    }

    [Fact]
    public async Task A_fallback_mint_replays_the_roll_with_the_killers_sheet()
    {
        var (h, rules, ledger) = await With14Rules();
        await using var _ = h;
        var ch = await LeasedHero(h, "Lucky", LuckyLevel);
        var noDrop = h.KillFor(h.Level, -1);
        var minted = await h.W(tx => ledger.MintDrops(tx, h.Level, ch, h.Token(ch), "heavy", [], noDrop, 0, h.Req()));
        Assert.Single(minted);
        Assert.Equal(["Lucky"], rules.Asked);
    }

    [Fact]
    public async Task A_kills_pile_rolls_with_the_killers_sheet()
    {
        var (h, rules, ledger) = await With14Rules();
        await using var _ = h;
        var killer = await LeasedHero(h, "Killer", 10);
        await h.W(tx => ledger.KillAustralium(tx, h.Level, killer, h.Token(killer), 1, "heavy", 1, h.Req()));
        Assert.Equal(["Killer"], rules.Asked);
    }

    [Fact]
    public async Task A_10_module_replays_its_own_roll_whatever_the_sheet()
    {
        var h = await LedgerHarness.Create();
        await using var _ = h;
        var ch = await LeasedHero(h, "Lucky", LuckyLevel);
        var reserve = await h.W(tx => h.Ledger.TakeReserve(tx, h.Level, ch, h.Token(ch), [(0, 1)], h.Req()));
        var noDrop = h.KillFor(h.Level, -1);
        var ledger = new DescentLedger(new SingleRulesProvider(new Contract10Rules(h.Rules)), Options.Create(h.Options));
        var e = await Assert.ThrowsAsync<HostRefusal>(() => h.W(tx => ledger.Reveal(tx, h.Level, ch, h.Token(ch), reserve[0].Id, noDrop, "heavy", [], h.Req())));
        Assert.Equal("forged_reveal", e.Reason);
    }

    [Fact]
    public void The_sheet_rolls_default_is_the_10_roll()
    {
        var f = new FakeGameRules();
        IGameRules rules = new Contract10Rules(f);
        var sheet = FakeGameRules.SheetCodec.Write(new FakeGameRules.Sheet("scout", "Ann", LuckyLevel, 0, 0, false, false));
        var rolls = Enumerable.Range(0, 64).Select(k => (uint)k).ToList();
        Assert.Equal(rolls.Select(k => f.KillRoll(1234, k, "heavy", 3, 2)), rolls.Select(k => rules.KillRoll(1234, k, "heavy", 3, 2, sheet)));
    }
}
