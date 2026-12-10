namespace PokeQuad.Sessions;

/// <summary>
/// Which saved profile each visible layout slot shows. Pure presentation state: assigning, moving, clearing or
/// resizing slots never starts, stops or deletes a session or a profile. A profile appears in at most one slot.
/// </summary>
public sealed class LayoutSlots
{
    public const int DefaultSlotCount = 4;
    /// <summary>Upper bound for any layout (diagnostics included). The 1.x window uses 4.</summary>
    public const int MaxSlotCount = 16;
    /// <summary>Kept for 1.x callers: the docked four-panel layout.</summary>
    public const int MaxSlots = DefaultSlotCount;

    private string?[] _slots;

    public LayoutSlots(int slotCount = DefaultSlotCount) => _slots = new string?[CheckCount(slotCount)];

    public int SlotCount => _slots.Length;
    public IReadOnlyList<string?> Assignments => _slots;

    public string? this[int slot] => _slots[CheckSlot(slot)];

    public void Assign(int slot, string? profileId)
    {
        CheckSlot(slot);
        if (profileId is not null)
        {
            int existing = Array.IndexOf(_slots, profileId);
            if (existing >= 0 && existing != slot)
                throw new InvalidOperationException($"Profile '{profileId}' is already shown in slot {existing}.");
        }
        _slots[slot] = profileId;
    }

    /// <summary>Replaces all assignments at once (the docked layout after any layout change).</summary>
    public void ReplaceAll(IReadOnlyList<string?> profileIds)
    {
        if (profileIds.Count > SlotCount) throw new ArgumentException($"At most {SlotCount} slots exist.", nameof(profileIds));
        string[] assigned = profileIds.OfType<string>().ToArray();
        if (assigned.Distinct(StringComparer.Ordinal).Count() != assigned.Length)
            throw new InvalidOperationException("A profile can be shown in only one slot.");
        for (int slot = 0; slot < SlotCount; slot++) _slots[slot] = slot < profileIds.Count ? profileIds[slot] : null;
    }

    public void Clear(int slot) => _slots[CheckSlot(slot)] = null;

    /// <summary>Removes a profile from whichever slot shows it. Returns the slot it was in.</summary>
    public int? Remove(string profileId)
    {
        int? slot = SlotOf(profileId);
        if (slot is int index) _slots[index] = null;
        return slot;
    }

    public int? SlotOf(string profileId)
    {
        int index = Array.IndexOf(_slots, profileId);
        return index < 0 ? null : index;
    }

    public int? FirstFreeSlot()
    {
        int index = Array.IndexOf(_slots, null);
        return index < 0 ? null : index;
    }

    /// <summary>
    /// Changes the number of slots. Profiles in removed slots are returned so the caller can move their
    /// sessions to the background; nothing is stopped.
    /// </summary>
    public IReadOnlyList<string> Resize(int slotCount)
    {
        CheckCount(slotCount);
        string[] displaced = _slots.Skip(slotCount).OfType<string>().ToArray();
        Array.Resize(ref _slots, slotCount);
        return displaced;
    }

    private int CheckSlot(int slot) =>
        slot >= 0 && slot < _slots.Length ? slot : throw new ArgumentOutOfRangeException(nameof(slot));

    private static int CheckCount(int count) =>
        count is >= 1 and <= MaxSlotCount ? count : throw new ArgumentOutOfRangeException(nameof(count));
}
