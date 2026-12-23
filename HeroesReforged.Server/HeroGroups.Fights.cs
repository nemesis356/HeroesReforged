using Jondo.Unity.ServerMods;

namespace HeroesReforged.Server;

internal sealed partial class HeroGroups : IFightParticipantPolicy
{
    [ThreadStatic]
    private static Queue<(long Id, string Name)>? _pendingControlledAdmissions;

    public IReadOnlyList<ControlledFightParticipant> SelectOpeningParticipants(long openerId, int places)
    {
        var selected = Of(openerId).Where(hero => !hero.Session.IsInFight).Take(places)
            .Select(hero => new ControlledFightParticipant(hero.Session, hero.ControllerId)).ToArray();
        _pendingControlledAdmissions = new Queue<(long Id, string Name)>();
        foreach (var participant in selected)
            _pendingControlledAdmissions.Enqueue((participant.Session.CharacterId, participant.Session.CharacterName));
        return selected;
    }

    public ControlledFightParticipant? FindParticipant(long characterId)
        => Find(characterId) is { } hero ? new(hero.Session, hero.ControllerId) : null;

    public bool ShouldPassTurn(long characterId) => Find(characterId)?.AutoPass == true;

    public bool ShouldPlayAutomatically(long characterId) => false;

    public IReadOnlyList<(int Slot, int Spell)> ArrangeControlledBar(int weaponSpell, bool withWeapon,
        IReadOnlyList<(int Slot, int Spell)> bar, IReadOnlyList<(int Spell, int Grade)> spells)
    {
        // Strictly preserve the hero's configured shortcut bar slots without auto-filling
        // unconfigured spells or forcibly prepending weaponSpell.
        var preserved = new List<(int Slot, int Spell)>();
        var seenSlots = new HashSet<int>();
        foreach (var slot in bar.OrderBy(slot => slot.Slot))
        {
            if (slot.Slot < 0 || !seenSlots.Add(slot.Slot)) continue;
            if (!withWeapon && slot.Spell == weaponSpell) continue;
            preserved.Add((slot.Slot, slot.Spell));
        }

        string heroLabel = "heroi";
        if (_pendingControlledAdmissions is { Count: > 0 } queue)
        {
            var next = queue.Dequeue();
            heroLabel = $"{next.Name} ({next.Id})";
        }
        log($"[Heroes Reforged] Barra real de {heroLabel}: {preserved.Count} slot(s) [{string.Join(", ", preserved.Select(s => $"{s.Slot}:{s.Spell}"))}] (grimorio={spells.Count}, autoFill=OFF)");
        return preserved;
    }

    public IReadOnlyList<(long Giver, long Recipient)> SelectLootRecipients(IReadOnlyList<long> winners)
    {
        var groups = winners.GroupBy(id => Find(id)?.ControllerId ?? id);
        var recipients = new List<(long Giver, long Recipient)>();
        foreach (var group in groups)
        {
            long recipient = LootTo(group.Key);
            if (recipient == 0 || !winners.Contains(recipient)) continue;
            foreach (long winner in group)
                if (winner != recipient) recipients.Add((winner, recipient));
        }
        return recipients;
    }

    public Task RestoreFollowerPresenceAsync(ICharacterSession controller)
    {
        Regroup(controller);
        return MasterMovedAsync(controller, 0);
    }
}
