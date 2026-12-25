namespace LocalExile.Client.Sdk;

/// <summary>Why native Atlas ascendancy wheels are not available (see <see cref="IAtlasAscendancyService.Reason"/>).</summary>
public enum AtlasAscendancyUnavailable
{
    /// <summary>Wheels are available.</summary>
    None = 0,

    /// <summary>This host has no native wheel support (older host, simulated bridge, or the <see cref="NullAtlasAscendancyService"/>).</summary>
    NotSupported = 1,

    /// <summary>The running client build has no wheel addresses (only 3.29.3d is supported for now).</summary>
    UnsupportedClientBuild = 2,

    /// <summary>A required client function or table no longer matches its expected bytes; nothing was hooked.</summary>
    SignatureMismatch = 3,

    /// <summary>The native shim lacks a capability the wheel needs (for example the Atlas renderer skip for wheel controls).</summary>
    NativeSupportMissing = 4,

    /// <summary>
    /// A native fault happened at runtime. Wheels are hidden and stay detached; clicks on wheel nodes are still
    /// swallowed so the stock Atlas never stages them.
    /// </summary>
    Faulted = 5,

    /// <summary>The host is shutting down.</summary>
    Disposed = 6,
}

/// <summary>
/// Mode of the Atlas passive tree view when a node was clicked (the view's mode byte; 3.29.3d <c>view+0x17b8</c>).
/// Values the host does not know are passed through unchanged.
/// </summary>
public enum AtlasTreeClickMode : byte
{
    /// <summary>Normal mode: a click on an unallocated node allocates it.</summary>
    Allocate = 0,

    /// <summary>Refund mode (Atlas refund points): a click refunds an allocated node.</summary>
    Refund = 1,

    /// <summary>Gold respec mode: a click refunds an allocated node for gold.</summary>
    GoldRespec = 2,
}

/// <summary>Why an Atlas ascendancy wheel was detached (see <see cref="IAtlasAscendancyWheel.Detached"/>).</summary>
public enum AtlasAscendancyDetachReason
{
    /// <summary>The mod called <see cref="IAtlasAscendancyWheel.Hide"/> or disposed the handle.</summary>
    Hidden = 0,

    /// <summary>
    /// The Atlas tree view was destroyed while the session goes on. The handle stays shown with its state and the host
    /// attaches the wheel again (raising <see cref="IAtlasAscendancyWheel.Attached"/>) when a new view exists.
    /// </summary>
    ViewDestroyed = 1,

    /// <summary>
    /// Disconnect or character change. The host cleared the state and the handle is no longer shown; call
    /// <see cref="IAtlasAscendancyWheel.Show"/> again once the server sent the new character's state. Not raised when the
    /// client is back in an area within 1.5 seconds (see the remarks of <see cref="IAtlasAscendancyWheel"/>).
    /// </summary>
    SessionEnded = 2,

    /// <summary>The service became unavailable (see <see cref="IAtlasAscendancyService.Reason"/>).</summary>
    Unavailable = 3,

    /// <summary>
    /// The definition could not be resolved against the client data when the host tried to attach it (missing Ascendancy
    /// row, no start node in the Atlas graph, ...). <see cref="IAtlasAscendancyWheel.LastError"/> says why. Raised once per
    /// <see cref="IAtlasAscendancyWheel.Show"/> even if the wheel was never attached.
    /// </summary>
    InvalidDefinition = 4,
}

/// <summary>Registration of one Atlas ascendancy wheel.</summary>
/// <param name="AscendancyId">
/// Id of the Ascendancy row the wheel shows (a mod-appended row, for example <c>"AtlasAsc_Cartographer"</c>). Its
/// PassiveSkills rows (those whose <c>AscendancyKey</c> is this row) must be in the Atlas passive graph, one of them with
/// <c>IsAscendancyStartingNode</c>.
/// </param>
/// <param name="CentreX">Wheel centre in Atlas passive graph coordinates, or <see langword="null"/> for the host default.</param>
/// <param name="CentreY">
/// Wheel centre in Atlas passive graph coordinates, or <see langword="null"/> for the host default (3.29.3d: 1500 units below
/// the Atlas origin, live-checked to sit clear of the main tree, the origin's point label and the stock button on the wheel's
/// edge).
/// </param>
public sealed record AtlasAscendancyDefinition(
    string AscendancyId,
    float? CentreX = null,
    float? CentreY = null)
{
    /// <summary>
    /// Whether the host adds the stock ascendancy button (the round button of the character tree's ascendancy panel) on the
    /// wheel's edge facing the Atlas origin. Clicking it opens or closes the wheel like in the character tree and raises
    /// <see cref="IAtlasAscendancyWheel.VisibleChanged"/>. Defaults to <see langword="false"/> (the mod opens the wheel
    /// through <see cref="IAtlasAscendancyWheel.Visible"/>).
    /// </summary>
    /// <remarks>
    /// Unreleased (Atlas ascendancy native UI); ignored by hosts without it and whenever
    /// <see cref="IAtlasAscendancyService.SupportsNativeUi"/> is <see langword="false"/>.
    /// </remarks>
    public bool ShowButton { get; init; }
}

/// <summary>One node of a resolved wheel.</summary>
/// <param name="GraphId">The node's Atlas passive graph id (<c>PassiveSkills.PassiveSkillGraphId</c>); the ids used in <see cref="AtlasAscendancyWheelState"/>.</param>
/// <param name="RowId">The PassiveSkills row <c>Id</c>, for mapping to the mod's own node ids.</param>
/// <param name="IsStart">Whether this is the ascendancy start node (<c>IsAscendancyStartingNode</c>).</param>
public sealed record AtlasAscendancyNode(ushort GraphId, string RowId, bool IsStart);

/// <summary>
/// What the wheel draws. The host applies the three sets as given and holds no allocation rules: it never derives one set
/// from another, never checks links or points, and never adds the start node.
/// </summary>
/// <param name="Allocated">Graph ids drawn allocated. Include the start node to draw it allocated, as stock ascendancy trees do.</param>
/// <param name="Allocatable">Graph ids drawn allocatable (frame, glow, "Click to allocate"); only consulted for ids not in <paramref name="Allocated"/>.</param>
/// <param name="Refundable">Graph ids the view treats as refundable in refund mode; only consulted for ids in <paramref name="Allocated"/>.</param>
/// <param name="Tag">
/// Opaque value echoed in <see cref="AtlasAscendancyNodeClick.Tag"/> for clicks made while this state was drawn (for example
/// the server revision). The host never compares tags; the last <see cref="IAtlasAscendancyWheel.Show"/> call wins.
/// </param>
public sealed record AtlasAscendancyWheelState(
    IReadOnlyCollection<ushort> Allocated,
    IReadOnlyCollection<ushort> Allocatable,
    IReadOnlyCollection<ushort> Refundable,
    long Tag = 0)
{
    /// <summary>A state with nothing allocated, allocatable or refundable.</summary>
    public static AtlasAscendancyWheelState Empty { get; } = new([], [], []);

    /// <summary>
    /// Unspent points the host shows in its own box in the Atlas tree header, styled like the stock "Points Left" box and
    /// worded like the character tree's ascendancy counter ("{0} Ascendancy Points Left", client language). 0 is shown;
    /// <see langword="null"/> (the default) shows no box. The value is display only; the host never checks it.
    /// </summary>
    /// <remarks>
    /// Unreleased (Atlas ascendancy native UI); ignored by hosts without it and whenever
    /// <see cref="IAtlasAscendancyService.SupportsNativeUi"/> is <see langword="false"/>.
    /// </remarks>
    public int? PointsLeft { get; init; }
}

/// <summary>Facts about a click on a wheel node. The stock Atlas staged nothing and sent nothing for it.</summary>
/// <param name="Node">The clicked node.</param>
/// <param name="WasAllocated">Whether the node was in <see cref="AtlasAscendancyWheelState.Allocated"/> of the drawn state.</param>
/// <param name="Mode">The Atlas tree view's mode at the click; a refund belongs to <see cref="AtlasTreeClickMode.Refund"/> or <see cref="AtlasTreeClickMode.GoldRespec"/>.</param>
/// <param name="Tag">The <see cref="AtlasAscendancyWheelState.Tag"/> of the drawn state.</param>
public sealed record AtlasAscendancyNodeClick(
    AtlasAscendancyNode Node,
    bool WasAllocated,
    AtlasTreeClickMode Mode,
    long Tag);

/// <summary>
/// Handle to a registered Atlas ascendancy wheel. At most one wheel (across all mods) is shown at a time.
/// </summary>
/// <remarks>
/// <para>Threading: <see cref="Show"/>, <see cref="Hide"/>, <see cref="Visible"/> and <see cref="IDisposable.Dispose"/> may be
/// called from any thread. The host takes a snapshot and applies it on the next game-thread frame drain, so a frame never mixes
/// two states. Events are raised on the game thread from the frame drain, never from inside a native hook; exceptions thrown
/// by handlers are caught and logged.</para>
/// <para>Lifecycle: the host attaches the wheel to the Atlas passive tree view whenever the handle is shown and a view
/// exists, re-applies <see cref="Visible"/> after every attach, and clears the state on disconnect or character change
/// (<see cref="AtlasAscendancyDetachReason.SessionEnded"/>). A reconnect or character change within 1.5 seconds counts as an
/// area change: the wheel keeps its old state (for the choice window see
/// <see cref="AtlasAscendancyChooserCloseReason.SessionEnded"/>). Ask the server for the state on every
/// <c>AreaEntered</c>, and call <see cref="Hide"/> or ignore clicks until it answers.</para>
/// <para>The host can add the stock open/close button (<see cref="AtlasAscendancyDefinition.ShowButton"/>) and a points box
/// in the Atlas header (<see cref="AtlasAscendancyWheelState.PointsLeft"/>), and the stock ascendancy choice window
/// (<see cref="IAtlasAscendancyService.ShowChooser"/>). Refusal messages and the rules for choosing or switching belong to
/// the mod.</para>
/// </remarks>
public interface IAtlasAscendancyWheel : IDisposable
{
    /// <summary>The definition this handle was registered with.</summary>
    AtlasAscendancyDefinition Definition { get; }

    /// <summary>Whether this handle holds the single shown slot (a <see cref="Show"/> succeeded and no <see cref="Hide"/>, session end or dispose since).</summary>
    bool IsShown { get; }

    /// <summary>Whether the wheel is currently attached to a live Atlas passive tree view.</summary>
    bool IsAttached { get; }

    /// <summary>The last problem with this wheel (data, conflict or fault), or <see langword="null"/>. Registration never throws for data.</summary>
    string? LastError { get; }

    /// <summary>The wheel's nodes, resolved from the client data. Empty until the host first resolves the definition (at the latest when it attaches).</summary>
    IReadOnlyList<AtlasAscendancyNode> Nodes { get; }

    /// <summary>
    /// Whether the wheel is open (drawn) while attached. The mod sets it, or the player toggles it with the stock button
    /// (<see cref="AtlasAscendancyDefinition.ShowButton"/>; the new value is then readable here and raised through
    /// <see cref="VisibleChanged"/>). Kept across re-attaches. Defaults to <see langword="true"/>.
    /// </summary>
    bool Visible { get; set; }

    /// <summary>
    /// Raised on the game thread when the player opened (<see langword="true"/>) or closed the wheel with the stock button.
    /// Not raised for changes the mod makes through <see cref="Visible"/>.
    /// </summary>
    /// <remarks>Unreleased (Atlas ascendancy native UI); never raised by hosts without it.</remarks>
    event Action<bool>? VisibleChanged { add { } remove { } }

    /// <summary>
    /// Shows this wheel with <paramref name="state"/>, or replaces the state if it is already shown. Ids not in
    /// <see cref="Nodes"/> are ignored.
    /// </summary>
    /// <param name="state">The state to draw.</param>
    /// <returns>
    /// <see langword="false"/> if another wheel is shown, the handle is disposed or the service is unavailable
    /// (<see cref="LastError"/> says which); otherwise <see langword="true"/>.
    /// </returns>
    bool Show(AtlasAscendancyWheelState state);

    /// <summary>Removes the wheel from the view, clears its state and releases the shown slot. Idempotent.</summary>
    void Hide();

    /// <summary>Raised when the player clicks a node of this wheel while it is attached.</summary>
    event Action<AtlasAscendancyNodeClick>? NodeClicked;

    /// <summary>Raised after the wheel was attached to a view (also after every re-attach).</summary>
    event Action? Attached;

    /// <summary>Raised after the wheel was detached, or when an attach attempt failed (<see cref="AtlasAscendancyDetachReason.InvalidDefinition"/>).</summary>
    event Action<AtlasAscendancyDetachReason>? Detached;
}

/// <summary>Why a native ascendancy chooser closed (see <see cref="IAtlasAscendancyChooser.Closed"/>).</summary>
/// <remarks>Unreleased (Atlas ascendancy native chooser).</remarks>
public enum AtlasAscendancyChooserCloseReason
{
    /// <summary>The player confirmed an ascendancy; <see cref="IAtlasAscendancyChooser.Confirmed"/> was raised just before. The request is finished.</summary>
    Confirmed = 0,

    /// <summary>
    /// The player closed the window without confirming (its close button, "Choose Later", or the Atlas passive tree closed).
    /// With <see cref="AtlasAscendancyChooserRequest.ReopenWithAtlas"/> the request stays active and the window opens again
    /// the next time the player opens the Atlas passive tree; otherwise the request is finished.
    /// </summary>
    Cancelled = 1,

    /// <summary>The mod disposed the handle, or another chooser request replaced it.</summary>
    Hidden = 2,

    /// <summary>
    /// Disconnect or character change. The request is finished; show a new one for the new character's state. Not raised
    /// when the client is back in an area within 1.5 seconds. A request that was waiting then stays active, and an open window
    /// ends with <see cref="Cancelled"/>, as if the player had closed it; dispose or replace the request.
    /// </summary>
    SessionEnded = 3,

    /// <summary>The service or the native chooser became unavailable (see <see cref="IAtlasAscendancyService.SupportsNativeChooser"/>).</summary>
    Unavailable = 4,

    /// <summary>
    /// The request does not match the client data (for example an id that is not an Atlas Ascendancy row);
    /// <see cref="IAtlasAscendancyChooser.LastError"/> says why. The request is finished.
    /// </summary>
    InvalidRequest = 5,
}

/// <summary>What a native Atlas ascendancy chooser offers.</summary>
/// <param name="AscendancyIds">
/// Ids of the Ascendancy rows to offer (mod-appended Atlas rows: <c>Character</c> null, as for
/// <see cref="AtlasAscendancyDefinition.AscendancyId"/>). One to three entries (the stock window lays out at most three);
/// the window shows them in the client's row order.
/// </param>
/// <remarks>
/// <para>Unreleased (Atlas ascendancy native chooser). The host shows the stock "choose your Ascendancy class" window with
/// these rows, over the Atlas passive tree. Confirming never sends the stock ascendancy packet; it raises
/// <see cref="IAtlasAscendancyChooser.Confirmed"/> and the mod asks its server.</para>
/// <para>Limit on 3.29.3d: the ids must be exactly the Atlas Ascendancy rows of the client data.</para>
/// </remarks>
public sealed record AtlasAscendancyChooserRequest(IReadOnlyList<string> AscendancyIds)
{
    /// <summary>
    /// The ascendancy already chosen, or <see langword="null"/> for a first choice. When set, the window opens on this
    /// entry with its "Change" button (switching), like the stock window for an ascended character.
    /// </summary>
    public string? CurrentId { get; init; }

    /// <summary>
    /// Whether the player may confirm. <see langword="false"/> greys out the "Change" button and blocks "Ascend" (the stock
    /// "you cannot change" state). Defaults to <see langword="true"/>.
    /// </summary>
    public bool CanChange { get; init; } = true;

    /// <summary>
    /// The text on the window's info plate (instead of the stock "Choose your Ascendancy class..." line), for example the
    /// unlock condition or the price of a switch. <see langword="null"/> keeps the stock text.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// When the player cancels, open the window again the next time they open the Atlas passive tree (until the mod
    /// disposes the handle or the player confirms). Defaults to <see langword="false"/>: one appearance.
    /// </summary>
    public bool ReopenWithAtlas { get; init; }
}

/// <summary>The player's choice in a native ascendancy chooser (see <see cref="IAtlasAscendancyChooser.Confirmed"/>).</summary>
/// <param name="AscendancyId">The Ascendancy row the player confirmed.</param>
/// <param name="Mode">
/// The Atlas passive tree's mode when the player confirmed; <see cref="AtlasTreeClickMode.GoldRespec"/> when the gold respec
/// toggle in the Atlas header was on (a mod may use it to pick the payment for a switch).
/// </param>
/// <remarks>Unreleased (Atlas ascendancy native chooser).</remarks>
public sealed record AtlasAscendancyChoice(string AscendancyId, AtlasTreeClickMode Mode);

/// <summary>
/// Handle to a native ascendancy chooser request (<see cref="IAtlasAscendancyService.ShowChooser"/>). At most one request
/// (across all mods) is active; a new one replaces it.
/// </summary>
/// <remarks>
/// <para>Unreleased (Atlas ascendancy native chooser). The host opens the window when the Atlas passive tree is open (at
/// once, or the next time the player opens it). Events are raised on the game thread from the frame drain; exceptions
/// thrown by handlers are caught and logged. <see cref="IDisposable.Dispose"/> closes the window and may be called from any
/// thread.</para>
/// </remarks>
public interface IAtlasAscendancyChooser : IDisposable
{
    /// <summary>The request this handle was created with.</summary>
    AtlasAscendancyChooserRequest Request { get; }

    /// <summary>Whether the request still waits for the player (not confirmed, closed for good, replaced or disposed).</summary>
    bool IsActive { get; }

    /// <summary>Whether the window is on screen now.</summary>
    bool IsOpen { get; }

    /// <summary>The last problem with this request, or <see langword="null"/>.</summary>
    string? LastError { get; }

    /// <summary>Raised when the player confirmed an ascendancy (before <see cref="Closed"/> with <see cref="AtlasAscendancyChooserCloseReason.Confirmed"/>).</summary>
    event Action<AtlasAscendancyChoice>? Confirmed;

    /// <summary>Raised when the window closed or the request ended without being shown (see the reasons).</summary>
    event Action<AtlasAscendancyChooserCloseReason>? Closed;
}

/// <summary>
/// Native Atlas ascendancy wheels: the stock passive tree view's ascendancy panel, attached to the Atlas passive tree and
/// driven by mod-supplied state.
/// </summary>
/// <remarks>
/// Unreleased; requires a matching host and shim and, for now, client 3.29.3d. A mod built against an SDK with this member
/// must declare a matching <c>sdkVersionRange</c>, because an older host has no <see cref="IGameServices.AtlasAscendancy"/>
/// and the access fails with <see cref="MissingMethodException"/>. When <see cref="IsAvailable"/> is
/// <see langword="false"/>, mods fall back to their own panel.
/// </remarks>
public interface IAtlasAscendancyService
{
    /// <summary>Whether wheels can be shown on this host, client build and shim.</summary>
    bool IsAvailable { get; }

    /// <summary>Why <see cref="IsAvailable"/> is <see langword="false"/>; <see cref="AtlasAscendancyUnavailable.None"/> when available.</summary>
    AtlasAscendancyUnavailable Reason { get; }

    /// <summary>
    /// Raised on the game thread when <see cref="IsAvailable"/>, <see cref="Reason"/>, <see cref="SupportsNativeUi"/> or
    /// <see cref="SupportsNativeChooser"/> changes.
    /// </summary>
    event Action? AvailabilityChanged;

    /// <summary>
    /// Whether the host draws the stock ascendancy button (<see cref="AtlasAscendancyDefinition.ShowButton"/>) and the
    /// header points box (<see cref="AtlasAscendancyWheelState.PointsLeft"/>) on this host and client build: their
    /// addresses and signatures are verified and the feature is enabled. Implies <see cref="IsAvailable"/>.
    /// </summary>
    /// <remarks>
    /// When <see langword="false"/>, <see cref="AtlasAscendancyDefinition.ShowButton"/> and
    /// <see cref="AtlasAscendancyWheelState.PointsLeft"/> are ignored and the mod must provide its own open/close control
    /// (setting <see cref="IAtlasAscendancyWheel.Visible"/>) and its own points display. The value can turn
    /// <see langword="false"/> during a session if the stock button fails; <see cref="AvailabilityChanged"/> is raised
    /// then. Service implementations that do not override it report <see langword="false"/> (default member).
    /// </remarks>
    bool SupportsNativeUi => false;

    /// <summary>
    /// Registers a wheel. Never throws for data problems (they show up in <see cref="IAtlasAscendancyWheel.LastError"/>);
    /// when the service is unavailable the returned handle is inert.
    /// </summary>
    /// <param name="definition">The wheel definition.</param>
    /// <returns>A handle; dispose it to remove the wheel.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is null.</exception>
    /// <exception cref="ArgumentException">The Ascendancy id is empty or a centre coordinate is not finite.</exception>
    IAtlasAscendancyWheel Register(AtlasAscendancyDefinition definition);

    /// <summary>
    /// Whether the host shows the stock ascendancy choice window for Atlas ascendancies (<see cref="ShowChooser"/>) on this
    /// host and client build: addresses and signatures verified and the feature enabled. Implies <see cref="IsAvailable"/>.
    /// </summary>
    /// <remarks>
    /// Unreleased (Atlas ascendancy native chooser). When <see langword="false"/>, <see cref="ShowChooser"/> returns an
    /// inactive handle (<see cref="IAtlasAscendancyChooser.IsActive"/> false, <see cref="IAtlasAscendancyChooser.LastError"/>
    /// says why) and the mod keeps its own choice panel. Can turn <see langword="false"/> during a session (fault); <see cref="AvailabilityChanged"/> is raised then.
    /// Service implementations that do not override it report <see langword="false"/> (default member).
    /// </remarks>
    bool SupportsNativeChooser => false;

    /// <summary>
    /// Asks the host to show the stock ascendancy choice window with <paramref name="request"/> over the Atlas passive tree
    /// (now if the tree is open, else the next time the player opens it). Replaces an active request. Never throws for data
    /// problems (they close the handle with <see cref="AtlasAscendancyChooserCloseReason.InvalidRequest"/>).
    /// </summary>
    /// <param name="request">What to offer.</param>
    /// <returns>A handle; dispose it to withdraw the request and close the window.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> or its id list is null.</exception>
    /// <exception cref="ArgumentException">
    /// The id list is empty, has more than three or duplicate ids, an empty id, or <see cref="AtlasAscendancyChooserRequest.CurrentId"/>
    /// is not in it.
    /// </exception>
    /// <remarks>Unreleased (Atlas ascendancy native chooser). The default implementation returns an inert handle.</remarks>
    IAtlasAscendancyChooser ShowChooser(AtlasAscendancyChooserRequest request) => NullAtlasAscendancyService.CreateInertChooser(request);
}

/// <summary>No-op fallback implementation of <see cref="IAtlasAscendancyService"/>; its handles are inert.</summary>
public sealed class NullAtlasAscendancyService : IAtlasAscendancyService
{
    /// <summary>Singleton instance.</summary>
    public static readonly NullAtlasAscendancyService Instance = new();

    private NullAtlasAscendancyService() { }

    /// <inheritdoc />
    public bool IsAvailable => false;

    /// <inheritdoc />
    public AtlasAscendancyUnavailable Reason => AtlasAscendancyUnavailable.NotSupported;

    /// <inheritdoc />
    public event Action? AvailabilityChanged { add { } remove { } }

    /// <inheritdoc />
    public bool SupportsNativeUi => false;

    /// <inheritdoc />
    public IAtlasAscendancyWheel Register(AtlasAscendancyDefinition definition)
    {
        ValidateDefinition(definition);
        return new InertWheel(definition);
    }

    /// <summary>Checks the arguments the way every implementation of <see cref="IAtlasAscendancyService.Register"/> does.</summary>
    /// <param name="definition">The definition to check.</param>
    /// <exception cref="ArgumentNullException"><paramref name="definition"/> is null.</exception>
    /// <exception cref="ArgumentException">The Ascendancy id is empty or a centre coordinate is not finite.</exception>
    public static void ValidateDefinition(AtlasAscendancyDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.AscendancyId, nameof(definition));
        if (definition.CentreX is { } x && !float.IsFinite(x))
        {
            throw new ArgumentException("CentreX must be finite.", nameof(definition));
        }

        if (definition.CentreY is { } y && !float.IsFinite(y))
        {
            throw new ArgumentException("CentreY must be finite.", nameof(definition));
        }
    }

    /// <inheritdoc />
    public bool SupportsNativeChooser => false;

    /// <inheritdoc />
    public IAtlasAscendancyChooser ShowChooser(AtlasAscendancyChooserRequest request) => CreateInertChooser(request);

    /// <summary>Checks the arguments the way every implementation of <see cref="IAtlasAscendancyService.ShowChooser"/> does.</summary>
    /// <param name="request">The request to check.</param>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> or its id list is null.</exception>
    /// <exception cref="ArgumentException">The id list is empty, too long, has duplicates or empty ids, or the current id is not in it.</exception>
    public static void ValidateChooserRequest(AtlasAscendancyChooserRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.AscendancyIds, nameof(request));
        if (request.AscendancyIds.Count is < 1 or > 3)
        {
            throw new ArgumentException("A chooser offers one to three ascendancies.", nameof(request));
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string id in request.AscendancyIds)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException("An Ascendancy id is empty.", nameof(request));
            }

            if (!seen.Add(id))
            {
                throw new ArgumentException($"Ascendancy id '{id}' is offered twice.", nameof(request));
            }
        }

        if (request.CurrentId is { } current && !seen.Contains(current))
        {
            throw new ArgumentException($"CurrentId '{current}' is not among the offered ids.", nameof(request));
        }
    }

    /// <summary>Validates <paramref name="request"/> and returns a handle that reports <see cref="AtlasAscendancyChooserCloseReason.Unavailable"/>.</summary>
    internal static IAtlasAscendancyChooser CreateInertChooser(AtlasAscendancyChooserRequest request)
    {
        ValidateChooserRequest(request);
        return new InertChooser(request);
    }

    private sealed class InertChooser(AtlasAscendancyChooserRequest request) : IAtlasAscendancyChooser
    {
        public AtlasAscendancyChooserRequest Request { get; } = request;
        public bool IsActive => false;
        public bool IsOpen => false;
        public string? LastError => "The native Atlas ascendancy chooser is not supported by this LECE host.";
        public event Action<AtlasAscendancyChoice>? Confirmed { add { } remove { } }
        public event Action<AtlasAscendancyChooserCloseReason>? Closed { add { } remove { } }
        public void Dispose() { }
    }

    private sealed class InertWheel(AtlasAscendancyDefinition definition) : IAtlasAscendancyWheel
    {
        public AtlasAscendancyDefinition Definition { get; } = definition;
        public bool IsShown => false;
        public bool IsAttached => false;
        public string? LastError => "Native Atlas ascendancy wheels are not supported by this LECE host.";
        public IReadOnlyList<AtlasAscendancyNode> Nodes => [];
        public bool Visible { get; set; } = true;

        public bool Show(AtlasAscendancyWheelState state)
        {
            ArgumentNullException.ThrowIfNull(state);
            return false;
        }

        public void Hide() { }
        public event Action<AtlasAscendancyNodeClick>? NodeClicked { add { } remove { } }
        public event Action? Attached { add { } remove { } }
        public event Action<AtlasAscendancyDetachReason>? Detached { add { } remove { } }
        public void Dispose() { }
    }
}
