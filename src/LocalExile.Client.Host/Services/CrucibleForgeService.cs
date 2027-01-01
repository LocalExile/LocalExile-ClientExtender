using System.Runtime.InteropServices;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Raw;

namespace LocalExile.Client.Host.Services;

/// <summary>
/// The server conversation of the Crucible Forge popup, which the 3.29 client lost. The popup's pages and passive tree
/// are listeners of the area's CrucibleRules object (ruleset 0x89) and still handle the calls that object no longer
/// makes, so the service makes them. The object is looked up for every call and never kept. The popup's three click
/// handlers are hooked only while a mod is subscribed.
/// </summary>
public sealed class CrucibleForgeService : ICrucibleForgeService, IDisposable
{
    internal const string InstanceClient = "world.get_instance_client";
    internal const string WeaponClicked = "ui.crucible_on_weapon_clicked";
    internal const string BackClicked = "ui.crucible_on_back_clicked";
    internal const string NodePressed = "ui.crucible_on_node_pressed";

    private const int ActiveRulesets = 0xcfd8;      // InstanceClient: std::vector<Ruleset*>
    private const int RulesetId = 0x08;
    private const uint CrucibleRules = 0x89;
    private const int HandleListeners = 0x18 + 0x08; // CrucibleRules: std::vector<Listener**>
    private const int DirectListeners = 0x18 + 0xa0; // CrucibleRules: std::vector<Listener*>
    private const int MaxItems = 256;

    // Virtual functions of a listener: (this, rules, argument). An item is (inventory id << 32 | item id).
    private const int OnItemSelected = 1;
    private const int OnExperiencePreview = 4;
    private const int OnCompleted = 6;

    private const int ElementFlags = 0x1e8;
    private const int ElementVisibleBit = 11;
    private const int SlotInventoryId = 0x668;
    private const int SlotItemId = 0x66c;
    private const int PageBackButton = 0x2e8;
    private const int TreeInteractive = 0x2b5;
    private const int TreeColumns = 0x6c0;          // std::vector of 8-byte column states; byte 4: a node is allocated
    private const int TreeRevealed = 0x780;
    private const int TreeColumnCount = 5;
    private const int NodeColumn = 0x2b0;
    private const int NodeRow = 0x2b4;
    private const int NodeState = 0x2ec;

    private readonly INativeBridge _bridge;
    private readonly IModScheduler _scheduler;
    private readonly Action<string, string, string> _log;
    private readonly bool _supported;
    private readonly object _sync = new();
    private readonly List<ulong> _hooks = [];
    private volatile Subscription[] _subscriptions = [];
    private volatile bool _failed, _disposed;

    public CrucibleForgeService(INativeBridge bridge, IModScheduler scheduler, Action<string, string, string> log)
    {
        _bridge = bridge;
        _scheduler = scheduler;
        _log = log;
        _supported = new[] { InstanceClient, WeaponClicked, BackClicked, NodePressed }
            .All(symbol => bridge.ResolveSymbol(symbol, out _, out _));
    }

    public bool IsAvailable => _supported && !_failed && !_disposed;

    public IDisposable Subscribe(Action<uint, uint> itemPicked, Action<int, int> nodePicked)
    {
        // Checks the arguments.
        IDisposable nothing = NullCrucibleForgeService.Instance.Subscribe(itemPicked, nodePicked);
        bool hookLeft = false;
        try
        {
            lock (_sync)
            {
                if (!IsAvailable)
                {
                    return nothing;
                }

                if (_hooks.Count == 0)
                {
                    InstallHooks(ref hookLeft);
                }

                Subscription subscription = new(this, itemPicked, nodePicked);
                _subscriptions = [.. _subscriptions, subscription];
                return subscription;
            }
        }
        finally
        {
            LogHookLeft(hookLeft);
        }
    }

    public void ShowItem(uint inventoryId, uint itemId) => Notify(OnItemSelected, Pack(inventoryId, itemId));

    public void ShowExperience(int experience) => Notify(OnExperiencePreview, (uint)Math.Max(0, experience));

    public void ShowCompleted(uint inventoryId, uint itemId) => Notify(OnCompleted, Pack(inventoryId, itemId));

    public void Dispose()
    {
        _disposed = true;
        End(static _ => true);
    }

    private static ulong Pack(uint inventoryId, uint itemId) => (ulong)inventoryId << 32 | itemId;

    private void Notify(int slot, ulong argument)
    {
        if (IsAvailable)
        {
            _scheduler.RunOnGameThread(() => NotifyListeners(slot, argument));
        }
    }

    private void NotifyListeners(int slot, ulong argument)
    {
        if (!IsAvailable)
        {
            return;
        }

        try
        {
            nint rules = FindRules();
            foreach (nint listener in Listeners(rules))
            {
                // A listener called before may have removed this one, or ended the ruleset.
                if (FindRules() == rules && Listeners(rules).Contains(listener) &&
                    TryRead(listener, out nint vtable) &&
                    TryRead(vtable + slot * nint.Size, out nint method) && method != 0)
                {
                    _bridge.InvokeNativeEx(method,
                    [
                        NativeCallArgument.FromInt(listener),
                        NativeCallArgument.FromInt(rules),
                        NativeCallArgument.FromUInt64(argument),
                    ]);
                }
            }
        }
        catch (InvalidOperationException ex) // the game's code threw: it is not what this service expects
        {
            _failed = true;
            _log("ERROR", "crucible", $"The Crucible Forge popup is off until the client restarts: {ex.Message}");
        }
    }

    private nint FindRules()
    {
        nint instance = _bridge.InvokeNative(InstanceClient, []);
        return instance == 0 ? 0 : ReadPointers(instance + ActiveRulesets)
            .FirstOrDefault(ruleset => TryRead(ruleset + RulesetId, out uint id) && id == CrucibleRules);
    }

    private List<nint> Listeners(nint rules)
    {
        if (rules == 0)
        {
            return [];
        }

        List<nint> listeners = ReadPointers(rules + DirectListeners);
        foreach (nint handle in ReadPointers(rules + HandleListeners))
        {
            if (TryRead(handle, out nint listener) && listener != 0)
            {
                listeners.Add(listener);
            }
        }

        return listeners;
    }

    /// <summary>
    /// The pointers of a std::vector. The client nulls an entry it removes while it walks the vector itself.
    /// </summary>
    private List<nint> ReadPointers(nint vector)
    {
        List<nint> pointers = [];
        int count = ReadVector(vector, out nint begin);
        for (int i = 0; i < count; i++)
        {
            if (TryRead(begin + i * nint.Size, out nint pointer) && pointer != 0)
            {
                pointers.Add(pointer);
            }
        }

        return pointers;
    }

    /// <summary>The number of 8-byte items in a std::vector; 0 when its pointers cannot be right.</summary>
    private int ReadVector(nint vector, out nint begin)
    {
        if (!TryRead(vector, out begin) || begin == 0 || !TryRead(vector + nint.Size, out nint end))
        {
            return 0;
        }

        ulong size = (ulong)end - (ulong)begin; // an end before the begin wraps to a size over the limit
        return size <= MaxItems * 8 && size % 8 == 0 ? (int)(size / 8) : 0;
    }

    private bool TryRead<T>(nint address, out T value) where T : unmanaged
    {
        value = default;
        return _bridge.TryReadMemory(address, MemoryMarshal.AsBytes(new Span<T>(ref value)));
    }

    // ---- clicks ------------------------------------------------------------------------------------------------

    private void OnWeaponClicked(HookContext call)
    {
        nint slot = (nint)call.Args[1];
        if (TryRead(slot + SlotInventoryId, out uint inventoryId) && inventoryId != 0 &&
            TryRead(slot + SlotItemId, out uint itemId) && itemId != 0)
        {
            Raise(subscription => subscription.ItemPicked(inventoryId, itemId));
        }
    }

    private void OnBackClicked(HookContext call)
    {
        // The client ignores the click while the button is hidden.
        if (TryRead((nint)call.Args[0] + PageBackButton, out nint button) &&
            TryRead(button + ElementFlags, out uint flags) && (flags >> ElementVisibleBit & 1) != 0)
        {
            Raise(subscription => subscription.ItemPicked(0, 0));
        }
    }

    private void OnNodePressed(HookContext call)
    {
        nint tree = (nint)call.Args[0];
        nint node = (nint)call.Args[1];
        // State 6, an allocated node, belongs to the client's own Orb of Scouring dialog (C→S 0x0116).
        if (!TryRead(tree + TreeInteractive, out byte interactive) || interactive != 1 ||
            !TryRead(tree + TreeRevealed, out byte revealed) || revealed == 0 ||
            !TryRead(node + NodeState, out byte state) || state is not (2 or 3 or 5) ||
            !TryRead(node + NodeColumn, out int column) || column is < 0 or >= TreeColumnCount ||
            !TryRead(node + NodeRow, out int row) || row < 0 || row > column ||
            column >= ReadVector(tree + TreeColumns, out nint columns) ||
            !TryRead(columns + column * 8 + 4, out byte allocated) || allocated != 0)
        {
            return;
        }

        Raise(subscription => subscription.NodePicked(column, row));
    }

    private void Raise(Action<Subscription> pick)
    {
        foreach (Subscription subscription in _subscriptions)
        {
            // A handler called before may have ended this subscription, or a call into the popup may have failed.
            if (IsAvailable && _subscriptions.Contains(subscription))
            {
                pick(subscription);
            }
        }
    }

    private void InstallHooks(ref bool hookLeft)
    {
        try
        {
            _hooks.Add(_bridge.InstallInlineHookChain(WeaponClicked, HookPhase.Pre, 0, OnWeaponClicked));
            _hooks.Add(_bridge.InstallInlineHookChain(BackClicked, HookPhase.Pre, 0, OnBackClicked));
            _hooks.Add(_bridge.InstallInlineHookChain(NodePressed, HookPhase.Pre, 0, OnNodePressed));
        }
        catch
        {
            hookLeft = RemoveHooks();
            throw;
        }
    }

    /// <summary>Returns whether a hook is left. The caller logs that after it leaves the lock.</summary>
    private bool RemoveHooks()
    {
        _hooks.RemoveAll(_bridge.RemoveHook);
        if (_hooks.Count == 0)
        {
            return false;
        }

        _failed = true; // hooking again would report every click twice
        return true;
    }

    private void LogHookLeft(bool hookLeft)
    {
        if (hookLeft)
        {
            _log("ERROR", "crucible",
                "The Crucible Forge popup is off until the client restarts: a click hook was not removed.");
        }
    }

    /// <summary>Ends subscriptions, and the hooks with the last one. Does nothing when they ended before.</summary>
    private void End(Predicate<Subscription> ends)
    {
        bool hookLeft = false;
        lock (_sync)
        {
            Subscription[] left = Array.FindAll(_subscriptions, subscription => !ends(subscription));
            if (left.Length < _subscriptions.Length)
            {
                _subscriptions = left;
                hookLeft = left.Length == 0 && RemoveHooks();
            }
        }

        LogHookLeft(hookLeft);
    }

    private sealed class Subscription(
        CrucibleForgeService service, Action<uint, uint> itemPicked, Action<int, int> nodePicked) : IDisposable
    {
        public Action<uint, uint> ItemPicked { get; } = itemPicked;
        public Action<int, int> NodePicked { get; } = nodePicked;
        public void Dispose() => service.End(other => other == this);
    }
}
