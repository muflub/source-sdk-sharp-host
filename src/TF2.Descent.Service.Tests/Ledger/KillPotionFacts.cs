using TF2.Descent.Service.Ledger;
using SourceSharp.Host.Abstractions;
using SourceSharp.Host.Contracts;
using SourceSharp.Host.Testing;

namespace TF2.Descent.Service.Tests.Ledger;

/// <summary>
/// SDK 2.10.1 / contract 1.4.1: <c>MintDrops</c> at tier -2 mints the potion the killer's roll of a kill gave
/// instead of an item, replayed through the rules' <c>KillPotion</c>, once per kill.
/// </summary>
public class KillPotionFacts
{
    static readonly CharacterSheet AnySheet = FakeGameRules.SheetCodec.Write(new FakeGameRules.Sheet("scout", "x", 1, 0, 0, false, false));

    static uint PotionKill(LedgerHarness h, bool potion)
    {
        for (uint k = 0; k < 10_000; k++)
        {
            bool gives = h.Rules.KillPotion(h.Level.Seed, k, "heavy", h.Level.Depth, 1, AnySheet) is not null;
            if (gives == potion && !h.Rules.KillRoll(h.Level.Seed, k, "heavy", h.Level.Depth, 1).Drop) return k;
        }
        throw new InvalidOperationException("no such kill");
    }

    static async Task<string> LeasedHero(LedgerHarness h)
    {
        var ch = await h.Character(name: "Killer");
        await h.Lease(ch, h.Level);
        return ch;
    }

    [Fact]
    public async Task A_potion_mint_puts_the_rolled_potion_on_the_floor_for_the_killer()
    {
        var h = await LedgerHarness.Create();
        await using var _ = h;
        var ch = await LeasedHero(h);
        var kill = PotionKill(h, potion: true);

        var minted = await h.W(tx => h.Ledger.MintDrops(tx, h.Level, ch, h.Token(ch), "heavy", [], kill, DescentLedger.PotionTier, h.Req()));

        var item = Assert.Single(minted);
        Assert.Equal(("health_small", OwnerKind.World, ch), (item.BaseType, item.OwnerKind, item.ForCharacter));
    }

    [Fact]
    public async Task A_potion_mint_for_a_kill_whose_roll_gave_none_is_refused()
    {
        var h = await LedgerHarness.Create();
        await using var _ = h;
        var ch = await LeasedHero(h);
        var kill = PotionKill(h, potion: false);

        var e = await Assert.ThrowsAsync<HostRefusal>(() => h.W(tx => h.Ledger.MintDrops(tx, h.Level, ch, h.Token(ch), "heavy", [], kill, DescentLedger.PotionTier, h.Req())));

        Assert.Equal("forged_reveal", e.Reason);
    }

    [Fact]
    public async Task A_champions_potion_and_its_boss_table_both_mint_for_one_kill_number()
    {
        var h = await LedgerHarness.Create();
        await using var _ = h;
        var ch = await LeasedHero(h);
        var kill = PotionKill(h, potion: true);

        var potion = await h.W(tx => h.Ledger.MintDrops(tx, h.Level, ch, h.Token(ch), "heavy", [], kill, DescentLedger.PotionTier, h.Req()));
        var boss = await h.W(tx => h.Ledger.MintDrops(tx, h.Level, ch, h.Token(ch), "heavy", [], kill, -1, h.Req()));

        Assert.Single(potion);
        Assert.NotEmpty(boss);
    }

    [Fact]
    public async Task A_kills_potion_is_minted_once()
    {
        var h = await LedgerHarness.Create();
        await using var _ = h;
        var ch = await LeasedHero(h);
        var kill = PotionKill(h, potion: true);
        await h.W(tx => h.Ledger.MintDrops(tx, h.Level, ch, h.Token(ch), "heavy", [], kill, DescentLedger.PotionTier, h.Req()));

        var e = await Assert.ThrowsAsync<HostRefusal>(() => h.W(tx => h.Ledger.MintDrops(tx, h.Level, ch, h.Token(ch), "heavy", [], kill, DescentLedger.PotionTier, h.Req())));

        Assert.Equal("forged_reveal", e.Reason);
    }
}
