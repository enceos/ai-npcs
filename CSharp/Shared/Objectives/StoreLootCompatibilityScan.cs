using Barotrauma;
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

/// <summary>
/// Incrementally checks whether one exact inventory can accept a STORE_LOOT item.
/// This is intentionally not an AIObjective: Lua can advance it in small slices
/// while another objective (for example AIObjectiveGoTo) remains active.
/// </summary>
public sealed class StoreLootCompatibilityScan
{
    private const double DefaultMillisecondsPerSlice = 0.35;
    private const double MinimumMillisecondsPerSlice = 0.05;
    private const double MaximumMillisecondsPerSlice = 5.0;
    private const int MaximumSlotsPerSlice = 1024;

    private enum ScanPhase
    {
        CachedSlot,
        Slots,
        ValidateSelection
    }

    private enum SlotKind
    {
        None,
        PartialStack,
        Empty,
        Compatible
    }

    private readonly struct SlotObservation
    {
        public readonly int Slot;
        public readonly SlotKind Kind;

        public SlotObservation(int slot, SlotKind kind)
        {
            Slot = slot;
            Kind = kind;
        }

        // A different-prefab slot can be technically compatible through a
        // component-specific combine action, but STORE_LOOT deliberately only
        // targets same-prefab stacks or empty slots.
        public bool CanAccept => Kind == SlotKind.PartialStack || Kind == SlotKind.Empty;
    }

    private readonly Item item;
    private readonly Inventory exactInventory;
    private readonly Item storageItem;
    private readonly int cachedSlot;
    private readonly int ownerThreadId;

    private ScanPhase phase;
    private int expectedCapacity;
    private int nextSlot;
    private int firstStackSlot;
    private int firstEmptySlot;
    private int selectedSlot;
    private SlotKind selectedKind;

    public bool IsCompleted { get; private set; }
    public bool IsCancelled { get; private set; }
    public bool CanAccept { get; private set; }
    public bool CachedSlotHit { get; private set; }
    public int Slot { get; private set; } = -1;
    public string SlotReason { get; private set; } = "";
    public int EmptySlots { get; private set; }
    public int StackSlots { get; private set; }
    public int CompatibleSlots { get; private set; }
    public int SlotsVisited { get; private set; }
    public int SliceCount { get; private set; }
    public int RestartCount { get; private set; }
    public double LastSliceMilliseconds { get; private set; }
    public double MaxSliceMilliseconds { get; private set; }
    public string FailureReason { get; private set; } = "";

    /// <param name="item">The exact item whose compatibility is being tested.</param>
    /// <param name="exactInventory">
    /// The exact destination inventory. The scanner never substitutes the storage
    /// item's OwnInventory, because nested STORE_LOOT targets may differ from it.
    /// </param>
    /// <param name="storageItem">A liveness sentinel for the indexed storage target.</param>
    /// <param name="cachedSlot">A previously selected zero-based slot, or -1.</param>
    public StoreLootCompatibilityScan(Item item, Inventory exactInventory, Item storageItem, int cachedSlot)
    {
        this.item = item;
        this.exactInventory = exactInventory;
        this.storageItem = storageItem;
        this.cachedSlot = cachedSlot;
        ownerThreadId = Environment.CurrentManagedThreadId;

        if (!InputsAreUsable(out string failure))
        {
            CompleteFailure(failure);
            return;
        }

        ResetScanState();
    }

    /// <summary>
    /// Advances the scan on its creating (game/Lua) thread. The slot count is a
    /// hard work cap. The Stopwatch cap is checked between slots; an individual
    /// Barotrauma inventory call cannot safely be interrupted midway through.
    /// </summary>
    /// <returns>True once the scan has completed or was cancelled.</returns>
    public bool Tick(double maxMilliseconds, int maxSlots)
    {
        if (IsCompleted) { return true; }

        SliceCount++;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (Environment.CurrentManagedThreadId != ownerThreadId)
            {
                CompleteFailure("wrong_thread");
                return true;
            }

            if (!InputsAreUsable(out string failure))
            {
                CompleteFailure(failure);
                return true;
            }

            int currentCapacity = SafeCapacity();
            if (currentCapacity != expectedCapacity)
            {
                if (!RestartAfterInstability()) { return true; }
            }

            double timeBudget = NormalizeTimeBudget(maxMilliseconds);
            int slotBudget = Math.Clamp(maxSlots, 1, MaximumSlotsPerSlice);
            int slotsThisSlice = 0;

            while (!IsCompleted)
            {
                // Always allow at least one inspected slot so very small budgets
                // cannot permanently starve a live scan.
                if (slotsThisSlice > 0 &&
                    (slotsThisSlice >= slotBudget || stopwatch.Elapsed.TotalMilliseconds >= timeBudget))
                {
                    break;
                }

                switch (phase)
                {
                    case ScanPhase.CachedSlot:
                    {
                        SlotObservation observation = ObserveSlot(cachedSlot, updateCounts: true);
                        slotsThisSlice++;
                        if (observation.CanAccept)
                        {
                            CachedSlotHit = true;
                            Select(observation);
                            phase = ScanPhase.ValidateSelection;
                        }
                        else
                        {
                            // The cached probe is only a fast path. If it misses,
                            // discard its counters before the exhaustive pass.
                            ResetResultCounters();
                            phase = ScanPhase.Slots;
                        }
                        break;
                    }

                    case ScanPhase.Slots:
                    {
                        if (nextSlot >= expectedCapacity)
                        {
                            if (!SelectBestScannedSlot()) { return true; }
                            break;
                        }

                        ObserveSlot(nextSlot++, updateCounts: true);
                        slotsThisSlice++;
                        break;
                    }

                    case ScanPhase.ValidateSelection:
                    {
                        SlotObservation validation = ObserveSlot(selectedSlot, updateCounts: false);
                        slotsThisSlice++;
                        if (validation.CanAccept && validation.Kind == selectedKind)
                        {
                            CompleteSuccess();
                        }
                        else if (!RestartAfterInstability())
                        {
                            return true;
                        }
                        break;
                    }
                }
            }
        }
        catch
        {
            // Lua receives a stable terminal state instead of an exception that
            // could strand STORE_LOOT's cooperative scheduler.
            CompleteFailure("inventory_scan_error");
        }
        finally
        {
            stopwatch.Stop();
            LastSliceMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
            if (LastSliceMilliseconds > MaxSliceMilliseconds)
            {
                MaxSliceMilliseconds = LastSliceMilliseconds;
            }
        }

        return IsCompleted;
    }

    /// <summary>Idempotently retires the userdata; later Tick calls are no-ops.</summary>
    public void Cancel()
    {
        if (IsCompleted) { return; }
        IsCancelled = true;
        FailureReason = "cancelled";
        IsCompleted = true;
    }

    private SlotObservation ObserveSlot(int slot, bool updateCounts)
    {
        SlotsVisited++;
        if (slot < 0 || slot >= SafeCapacity())
        {
            return new SlotObservation(slot, SlotKind.None);
        }

        Item slotItem;
        bool canPut;
        try
        {
            slotItem = exactInventory.GetItemAt(slot);
            // Match OrdersInventoryCanPutInSlot: ignoreCondition=true lets the
            // inventory apply its own stacking and ItemContainer restrictions.
            canPut = exactInventory.CanBePutInSlot(item, slot, true);
        }
        catch
        {
            return new SlotObservation(slot, SlotKind.None);
        }

        if (!canPut) { return new SlotObservation(slot, SlotKind.None); }

        SlotKind kind;
        if (slotItem == null)
        {
            kind = SlotKind.Empty;
        }
        else if (ItemsHaveSamePrefab(slotItem, item))
        {
            kind = SlotKind.PartialStack;
        }
        else
        {
            // Count component-specific compatibility for diagnostics, but do not
            // select a different-prefab combine target for STORE_LOOT.
            kind = SlotKind.Compatible;
        }

        if (updateCounts)
        {
            CompatibleSlots++;
            switch (kind)
            {
                case SlotKind.PartialStack:
                    StackSlots++;
                    if (firstStackSlot < 0) { firstStackSlot = slot; }
                    break;
                case SlotKind.Empty:
                    EmptySlots++;
                    if (firstEmptySlot < 0) { firstEmptySlot = slot; }
                    break;
                case SlotKind.Compatible:
                    break;
            }
        }

        return new SlotObservation(slot, kind);
    }

    private bool SelectBestScannedSlot()
    {
        if (!InputsAreUsable(out string failure))
        {
            CompleteFailure(failure);
            return false;
        }

        if (SafeCapacity() != expectedCapacity)
        {
            return RestartAfterInstability();
        }

        if (firstStackSlot >= 0)
        {
            Select(new SlotObservation(firstStackSlot, SlotKind.PartialStack));
        }
        else if (firstEmptySlot >= 0)
        {
            Select(new SlotObservation(firstEmptySlot, SlotKind.Empty));
        }
        else
        {
            CanAccept = false;
            Slot = -1;
            SlotReason = "";
            IsCompleted = true;
            return false;
        }

        phase = ScanPhase.ValidateSelection;
        return true;
    }

    private void Select(SlotObservation observation)
    {
        selectedSlot = observation.Slot;
        selectedKind = observation.Kind;
    }

    private void CompleteSuccess()
    {
        if (!InputsAreUsable(out string failure))
        {
            CompleteFailure(failure);
            return;
        }

        CanAccept = true;
        switch (selectedKind)
        {
            case SlotKind.PartialStack:
                Slot = selectedSlot;
                SlotReason = "partial-stack";
                break;
            case SlotKind.Empty:
                Slot = selectedSlot;
                SlotReason = "empty-slot";
                break;
            default:
                CompleteFailure("invalid_selected_slot");
                return;
        }
        IsCompleted = true;
    }

    private bool RestartAfterInstability()
    {
        if (RestartCount >= 1)
        {
            CompleteFailure("inventory_changed_during_scan");
            return false;
        }

        RestartCount++;
        ResetScanState();
        return true;
    }

    private void ResetScanState()
    {
        expectedCapacity = SafeCapacity();
        nextSlot = 0;
        firstStackSlot = -1;
        firstEmptySlot = -1;
        selectedSlot = -1;
        selectedKind = SlotKind.None;

        CanAccept = false;
        CachedSlotHit = false;
        Slot = -1;
        SlotReason = "";
        ResetResultCounters();
        FailureReason = "";

        phase = cachedSlot >= 0 && cachedSlot < expectedCapacity
            ? ScanPhase.CachedSlot
            : ScanPhase.Slots;
    }

    private void ResetResultCounters()
    {
        firstStackSlot = -1;
        firstEmptySlot = -1;
        EmptySlots = 0;
        StackSlots = 0;
        CompatibleSlots = 0;
    }

    private bool InputsAreUsable(out string failure)
    {
        if (item == null || item.Removed || item.Prefab == null)
        {
            failure = "item_unavailable";
            return false;
        }
        if (exactInventory == null)
        {
            failure = "inventory_unavailable";
            return false;
        }
        if (storageItem == null || storageItem.Removed)
        {
            failure = "storage_item_unavailable";
            return false;
        }

        failure = "";
        return true;
    }

    private int SafeCapacity()
    {
        try { return Math.Max(0, exactInventory?.Capacity ?? 0); }
        catch { return 0; }
    }

    private void CompleteFailure(string reason)
    {
        CanAccept = false;
        Slot = -1;
        SlotReason = "";
        FailureReason = reason ?? "inventory_scan_error";
        IsCompleted = true;
    }

    private static bool ItemsHaveSamePrefab(Item first, Item second)
    {
        if (first?.Prefab == null || second?.Prefab == null) { return false; }
        return ReferenceEquals(first.Prefab, second.Prefab) ||
               first.Prefab.Identifier == second.Prefab.Identifier;
    }

    private static double NormalizeTimeBudget(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0.0)
        {
            value = DefaultMillisecondsPerSlice;
        }
        return Math.Clamp(value, MinimumMillisecondsPerSlice, MaximumMillisecondsPerSlice);
    }
}
