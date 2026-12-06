using TF2.Descent.Service.Ledger;
using Microsoft.Extensions.Options;
using SourceSharp.Host.Abstractions;
using SourceSharp.Host.Contracts;
using SourceSharp.Host.Testing;

namespace TF2.Descent.Service.Tests.Ledger;

/// <summary>
/// SDK 2.9.1: looting the hero's own corpse puts things back where he carried them, as the game's
/// own recovery does (Descent's InventoryRules.Recover). Worn items go back on to their old
/// equipment slot and belt items to their old belt slot, when that slot is free and the rules take
/// the item there. Everything else goes into the backpack, and what does not fit stays on the
/// corpse. Last, an item packed only because a starting-kit item holds its old slot takes that
/// slot back, and the kit item moves to the backpack cell it got.
/// </summary>
public class LootCorpseFacts
{
    const string Potion = "health_small";
    const int Hat = 3; // FakeGameRules.Slots[3]

    /// <summary>FakeGameRules' containers with a kit that is worn as well as belted: a gun in the primary slot, a potion on belt 0.</summary>
    sealed class WornKit(FakeGameRules f) : Contract10Rules(f), IGameRules
    {
        public int ContainerSlots(CharacterSheet sheet, ItemContainer container) => Fake.ContainerSlots(sheet, container);
        public string? PlaceRefusal(CharacterSheet sheet, RolledItem item, ItemContainer container, int slot) => Fake.PlaceRefusal(sheet, item, container, slot);
        public IReadOnlyList<StartingItem> StartingKit(string className, CharacterSheet sheet, ulong seed) =>
        [
            new(Fake.RollItem(new ItemRollContext(className, 1, 0, 1, 0, "kit", FakeGameRules.NamedBase + "scattergun"), seed), ItemContainer.Equipped, 0),
            new(Fake.RollItem(new ItemRollContext(className, 1, 0, 1, 0, "kit", FakeGameRules.NamedBase + Potion), seed + 1), ItemContainer.Belt, 0),
        ];
    }

    /// <summary>FakeGameRules, except that nothing may be worn in the hat slot any more (a respec, a requirement).</summary>
    sealed class NoHats(FakeGameRules f) : Contract10Rules(f), IGameRules
    {
        public int ContainerSlots(CharacterSheet sheet, ItemContainer container) => Fake.ContainerSlots(sheet, container);
        public string? PlaceRefusal(CharacterSheet sheet, RolledItem item, ItemContainer container, int slot) =>
            container == ItemContainer.Equipped && slot == Hat ? "too_weak" : Fake.PlaceRefusal(sheet, item, container, slot);
        public IReadOnlyList<StartingItem> StartingKit(string className, CharacterSheet sheet, ulong seed) => Fake.StartingKit(className, sheet, seed);
    }

    static async Task<(LedgerHarness H, string Ch)> On()
    {
        var h = await LedgerHarness.Create();
        var ch = await h.Character();
        await h.Lease(ch, h.Level);
        return (h, ch);
    }

    static DescentLedger With(LedgerHarness h, Func<FakeGameRules, IGameRules> rules) =>
        new(new SingleRulesProvider(rules(h.Rules)), Options.Create(h.Options));

    static Task<ItemRecord> Move(LedgerHarness h, string ch, string itemId, ItemContainer container, int slot, DescentLedger? ledger = null) =>
        h.W(tx => (ledger ?? h.Ledger).Move(tx, h.Level, ch, h.Token(ch), itemId, container, slot, h.Req()));

    static Task<IReadOnlyList<ItemRecord>> Die(LedgerHarness h, string ch, DescentLedger? ledger = null) =>
        h.W(tx => (ledger ?? h.Ledger).RecordDeath(tx, h.Level, ch, h.Token(ch), h.Req()));

    static Task<IReadOnlyList<ItemRecord>> Loot(LedgerHarness h, string ch, DescentLedger? ledger = null) =>
        h.W(tx => (ledger ?? h.Ledger).LootCorpse(tx, h.Level, ch, h.Token(ch), h.Req()));

    static async Task<(OwnerKind, ItemContainer, int)> Where(LedgerHarness h, string itemId)
    {
        var i = (await h.R(tx => tx.Items.Get(itemId)))!;
        return (i.OwnerKind, i.Container, i.Slot);
    }

    [Fact]
    public async Task A_worn_item_goes_back_on_to_its_old_equipment_slot()
    {
        var (h, ch) = await On();
        await using var _ = h;
        var hat = await h.Give(ch);
        await Move(h, ch, hat.Id, ItemContainer.Equipped, Hat);
        await Die(h, ch);
        Assert.Equal((OwnerKind.Corpse, ItemContainer.Equipped, Hat), await Where(h, hat.Id)); // the corpse keeps the place
        await Loot(h, ch);
        Assert.Equal((OwnerKind.Character, ItemContainer.Equipped, Hat), await Where(h, hat.Id));
    }

    [Fact]
    public async Task A_belt_potion_goes_back_to_its_old_belt_slot_when_it_is_free()
    {
        var (h, ch) = await On();
        await using var _ = h;
        var potion = await h.Give(ch, baseType: Potion);
        await Move(h, ch, potion.Id, ItemContainer.Belt, 3); // the fake kit takes belt 0..2
        await Die(h, ch);
        await Loot(h, ch);
        Assert.Equal((OwnerKind.Character, ItemContainer.Belt, 3), await Where(h, potion.Id));
    }

    [Fact]
    public async Task A_backpack_item_goes_to_the_first_free_backpack_cell()
    {
        var (h, ch) = await On();
        await using var _ = h;
        var gun = await h.Give(ch, slot: 7);
        await Die(h, ch);
        await Loot(h, ch);
        Assert.Equal((OwnerKind.Character, ItemContainer.Backpack, 0), await Where(h, gun.Id));
    }

    [Fact]
    public async Task A_belt_potion_takes_its_slot_back_from_the_kit_and_the_kit_potion_goes_to_the_backpack()
    {
        var (h, ch) = await On();
        await using var _ = h;
        var potion = await h.Give(ch, baseType: Potion);
        await Move(h, ch, potion.Id, ItemContainer.Belt, 0);
        await Die(h, ch);
        var kitOnBelt0 = (await h.R(tx => tx.Items.Query(new ItemQuery(OwnerKind: OwnerKind.Character, OwnerId: ch))))
            .Single(i => i.Container == ItemContainer.Belt && i.Slot == 0);
        await Loot(h, ch);
        Assert.Equal((OwnerKind.Character, ItemContainer.Belt, 0), await Where(h, potion.Id));
        Assert.Equal((OwnerKind.Character, ItemContainer.Backpack, 0), await Where(h, kitOnBelt0.Id));
    }

    [Fact]
    public async Task A_worn_item_takes_its_slot_back_from_a_worn_kit_item()
    {
        var (h, ch) = await On();
        await using var _ = h;
        var ledger = With(h, f => new WornKit(f));
        var gun = await h.Give(ch);
        await Move(h, ch, gun.Id, ItemContainer.Equipped, 0, ledger);
        await Die(h, ch, ledger);
        var kitGun = (await h.R(tx => tx.Items.Query(new ItemQuery(OwnerKind: OwnerKind.Character, OwnerId: ch))))
            .Single(i => i.Container == ItemContainer.Equipped);
        await Loot(h, ch, ledger);
        Assert.Equal((OwnerKind.Character, ItemContainer.Equipped, 0), await Where(h, gun.Id));
        Assert.Equal((OwnerKind.Character, ItemContainer.Backpack, 0), await Where(h, kitGun.Id));
    }

    [Fact]
    public async Task A_slot_held_by_an_item_that_is_not_kit_keeps_it_and_the_corpse_item_is_packed()
    {
        var (h, ch) = await On();
        await using var _ = h;
        var hat = await h.Give(ch);
        await Move(h, ch, hat.Id, ItemContainer.Equipped, Hat);
        await Die(h, ch);
        var found = await h.Give(ch); // picked up on the way back, and worn
        await Move(h, ch, found.Id, ItemContainer.Equipped, Hat);
        await Loot(h, ch);
        Assert.Equal((OwnerKind.Character, ItemContainer.Equipped, Hat), await Where(h, found.Id));
        var (owner, container, _) = await Where(h, hat.Id);
        Assert.Equal((OwnerKind.Character, ItemContainer.Backpack), (owner, container));
    }

    [Fact]
    public async Task An_item_the_rules_no_longer_take_in_its_old_slot_is_packed()
    {
        var (h, ch) = await On();
        await using var _ = h;
        var hat = await h.Give(ch);
        await Move(h, ch, hat.Id, ItemContainer.Equipped, Hat);
        await Die(h, ch);
        await Loot(h, ch, With(h, f => new NoHats(f)));
        Assert.Equal((OwnerKind.Character, ItemContainer.Backpack, 0), await Where(h, hat.Id));
    }

    [Fact]
    public async Task What_does_not_fit_stays_on_the_corpse_with_its_place_kept()
    {
        var (h, ch) = await On();
        await using var _ = h;
        var ledger = new DescentLedger(new SingleRulesProvider(new FakeGameRules { Backpack = 1 }), Options.Create(h.Options));
        var hat = await h.Give(ch);
        await Move(h, ch, hat.Id, ItemContainer.Equipped, Hat, ledger);
        await Die(h, ch, ledger);
        var worn = await h.Give(ch); // on the way back: a hat worn in the old one's slot,
        await Move(h, ch, worn.Id, ItemContainer.Equipped, Hat, ledger);
        await h.Give(ch, slot: 0); // and the one backpack cell full
        Assert.Empty(await Loot(h, ch, ledger));
        Assert.Equal((OwnerKind.Corpse, ItemContainer.Equipped, Hat), await Where(h, hat.Id));
    }

    [Fact]
    public async Task The_result_is_every_item_that_moved_as_it_is_after()
    {
        var (h, ch) = await On();
        await using var _ = h;
        var potion = await h.Give(ch, baseType: Potion);
        await Move(h, ch, potion.Id, ItemContainer.Belt, 0);
        var gun = await h.Give(ch);
        await Die(h, ch);
        var kitOnBelt0 = (await h.R(tx => tx.Items.Query(new ItemQuery(OwnerKind: OwnerKind.Character, OwnerId: ch))))
            .Single(i => i.Container == ItemContainer.Belt && i.Slot == 0);
        var looted = (await Loot(h, ch)).ToDictionary(i => i.Id, i => (i.OwnerKind, i.Container, i.Slot));
        Assert.Equal(new[] { potion.Id, gun.Id, kitOnBelt0.Id }.Order(), looted.Keys.Order());
        foreach (var (id, place) in looted) Assert.Equal(await Where(h, id), place);
        Assert.Equal((OwnerKind.Character, ItemContainer.Belt, 0), looted[potion.Id]);
        await h.AssertBalanced();
    }
}
