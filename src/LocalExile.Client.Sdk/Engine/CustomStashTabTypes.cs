using LocalExile.Client.Sdk.Assets;

namespace LocalExile.Client.Sdk.Engine;

/// <summary>
/// Declarative slot registration for a grid-backed native custom stash tab (Path A).
/// Mods declare items by <see cref="Key"/>, <see cref="BaseItemTypeId"/>, optional <see cref="Group"/>,
/// and ascending <see cref="Order"/> without hardcoding backing grid coordinates or screen pixels.
/// </summary>
public sealed record CustomStashTabSlotDeclaration(
    string Key,
    string BaseItemTypeId,
    string? Group = null,
    int Order = 0,
    int WidthCells = 1,
    int HeightCells = 1);

/// <summary>
/// Visual and layout options for a named grid-backed custom stash tab.
/// </summary>
public sealed record CustomStashTabOptions(
    string TabName,
    StashKind StashKind = StashKind.Personal,
    float CellSizePx = 0f,
    float HorizontalGapPx = 12f,
    float VerticalGapPx = 12f,
    float GroupGapPx = 28f,
    float PaddingPx = 28f,
    bool DrawSlotSockets = true,
    string? BackdropVfsPath = null);

/// <summary>
/// Concrete backing cell mapping and screen-space placement for a single native slot grid.
/// </summary>
public readonly record struct CustomStashTabSlotLayout(
    string Key,
    string BaseItemTypeId,
    string Group,
    int Order,
    int Col,
    int Row,
    int WidthCells,
    int HeightCells,
    float X,
    float Y,
    float CellSizePx);

/// <summary>
/// Snapshot of the currently active native <c>StashGridPage</c> reported by the shim.
/// </summary>
public readonly record struct CustomStashTabPageInfo(
    nint PageHandle,
    nint OriginalGridHandle,
    uint TabIndex,
    StashKind StashKind,
    uint InventoryId,
    bool IsQuad,
    bool IsCustom,
    uint ActiveSlots,
    float PageWidth,
    float PageHeight);

/// <summary>
/// Manages grid-backed native custom stash tabs (Path A): keeps the backing tab as a vanilla
/// Normal/Premium (<c>12x12</c>) or Quad (<c>24x24</c>) stash tab for save safety, hides its
/// original grid, mounts a copyright-safe procedural DDS backdrop behind the slots, and creates
/// one real native <c>InventoryGrid</c> child per registered slot.
/// </summary>
public interface ICustomStashTabService
{
    /// <summary>Registers a single custom slot into the named grid stash tab.</summary>
    IDisposable RegisterSlot(string tabName, CustomStashTabSlotDeclaration slot, CustomStashTabOptions? options = null);

    /// <summary>Registers multiple custom slots into the named grid stash tab as one disposable handle.</summary>
    IDisposable RegisterSlots(string tabName, IEnumerable<CustomStashTabSlotDeclaration> slots, CustomStashTabOptions? options = null);

    /// <summary>Configures visual/layout options for the named grid stash tab.</summary>
    IDisposable ConfigureTab(string tabName, CustomStashTabOptions options);

    /// <summary>Deterministically computes the current layout for <paramref name="tabName"/>.</summary>
    IReadOnlyList<CustomStashTabSlotLayout> PlanLayout(string tabName, float pageWidth, float pageHeight, bool isQuad);

    /// <summary>Returns the currently registered custom stash tab names.</summary>
    IReadOnlyList<string> GetRegisteredTabNames();

    /// <summary>Synchronizes the currently visible stash tab with registered custom layouts.</summary>
    void SyncActiveTab();
}

/// <summary>No-op fallback implementation of <see cref="ICustomStashTabService"/>.</summary>
public sealed class NullCustomStashTabService : ICustomStashTabService
{
    /// <summary>Singleton no-op instance.</summary>
    public static readonly NullCustomStashTabService Instance = new();

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    private NullCustomStashTabService() { }

    /// <inheritdoc/>
    public IDisposable RegisterSlot(string tabName, CustomStashTabSlotDeclaration slot, CustomStashTabOptions? options = null) =>
        EmptyDisposable.Instance;

    /// <inheritdoc/>
    public IDisposable RegisterSlots(string tabName, IEnumerable<CustomStashTabSlotDeclaration> slots, CustomStashTabOptions? options = null) =>
        EmptyDisposable.Instance;

    /// <inheritdoc/>
    public IDisposable ConfigureTab(string tabName, CustomStashTabOptions options) =>
        EmptyDisposable.Instance;

    /// <inheritdoc/>
    public IReadOnlyList<CustomStashTabSlotLayout> PlanLayout(string tabName, float pageWidth, float pageHeight, bool isQuad) => [];

    /// <inheritdoc/>
    public IReadOnlyList<string> GetRegisteredTabNames() => [];

    /// <inheritdoc/>
    public void SyncActiveTab() { }
}

/// <summary>
/// Deterministic multi-mod layout planner and copyright-safe procedural slate-teal engraved stone
/// backdrop generator for Path A grid-backed custom stash tabs.
/// </summary>
public static class CustomStashTabLayoutPlanner
{
    /// <summary>Normal/Premium stash tab backing grid dimensions (<c>12x12 = 144</c> cells).</summary>
    public const int NormalGridCols = 12;

    /// <summary>Normal/Premium stash tab backing grid height.</summary>
    public const int NormalGridRows = 12;

    /// <summary>Quad stash tab backing grid dimensions (<c>24x24 = 576</c> cells).</summary>
    public const int QuadGridCols = 24;

    /// <summary>Quad stash tab backing grid height.</summary>
    public const int QuadGridRows = 24;

    /// <summary>
    /// Deterministically orders declarations by <c>(Group, Order, Key)</c>, assigns non-overlapping
    /// backing <c>(Col, Row)</c> cells inside <c>12x12</c> or <c>24x24</c>, and centers each group
    /// cleanly inside <paramref name="pageWidth"/> × <paramref name="pageHeight"/>.
    /// </summary>
    public static IReadOnlyList<CustomStashTabSlotLayout> Plan(
        IReadOnlyList<CustomStashTabSlotDeclaration> declarations,
        float pageWidth,
        float pageHeight,
        bool isQuad,
        CustomStashTabOptions options)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        ArgumentNullException.ThrowIfNull(options);
        if (declarations.Count == 0)
        {
            return [];
        }

        int gridCols = isQuad ? QuadGridCols : NormalGridCols;
        int gridRows = isQuad ? QuadGridRows : NormalGridRows;
        float effW = pageWidth > 64f ? pageWidth : 648f;
        float effH = pageHeight > 64f ? pageHeight : 648f;

        // Deduplicate by Key (last writer wins if two declarations collide).
        var byKey = new Dictionary<string, CustomStashTabSlotDeclaration>(StringComparer.Ordinal);
        foreach (CustomStashTabSlotDeclaration d in declarations)
        {
            if (string.IsNullOrWhiteSpace(d.Key))
            {
                throw new ArgumentException("Custom stash slot declaration Key must be non-empty.", nameof(declarations));
            }
            if (d.WidthCells <= 0 || d.HeightCells <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(declarations), $"Slot '{d.Key}' must have positive cell dimensions.");
            }
            if (d.WidthCells > gridCols || d.HeightCells > gridRows)
            {
                throw new InvalidOperationException(
                    $"Slot '{d.Key}' ({d.WidthCells}x{d.HeightCells}) exceeds backing grid ({gridCols}x{gridRows}).");
            }
            byKey[d.Key] = d;
        }

        var sorted = byKey.Values
            .OrderBy(d => d.Group ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Order)
            .ThenBy(d => d.Key, StringComparer.Ordinal)
            .ToList();

        // Allocate non-overlapping (col, row) positions using a simple first-fit occupancy grid.
        var occupied = new bool[gridCols, gridRows];
        var cells = new List<(CustomStashTabSlotDeclaration Decl, int Col, int Row)>(sorted.Count);
        foreach (CustomStashTabSlotDeclaration decl in sorted)
        {
            if (!TryAllocateCell(occupied, gridCols, gridRows, decl.WidthCells, decl.HeightCells, out int col, out int row))
            {
                throw new InvalidOperationException(
                    $"Custom stash tab '{options.TabName}' ran out of backing cells ({gridCols}x{gridRows}) while placing '{decl.Key}'.");
            }
            for (int dy = 0; dy < decl.HeightCells; dy++)
            {
                for (int dx = 0; dx < decl.WidthCells; dx++)
                {
                    occupied[col + dx, row + dy] = true;
                }
            }
            cells.Add((decl, col, row));
        }

        // Determine rendered cell pixel size (keep native PoE feel on both Normal and Quad tabs).
        float defaultCell = Math.Clamp(effW / 12f, 44f, 62f);
        float cellPx = options.CellSizePx > 0f ? options.CellSizePx : defaultCell;
        float gapX = Math.Max(0f, options.HorizontalGapPx);
        float gapY = Math.Max(0f, options.VerticalGapPx);
        float groupGap = Math.Max(0f, options.GroupGapPx);
        float pad = Math.Max(0f, options.PaddingPx);
        float usableW = Math.Max(cellPx, effW - (pad * 2f));
        float usableH = Math.Max(cellPx, effH - (pad * 2f));

        // Wrap each group into centered horizontal rows.
        var groups = cells
            .GroupBy(c => c.Decl.Group ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var visualRows = new List<(bool StartNewGroup, float RowWidth, float RowHeight, List<(CustomStashTabSlotDeclaration Decl, int Col, int Row, float W, float H)> Items)>();
        for (int gi = 0; gi < groups.Count; gi++)
        {
            var items = groups[gi].ToList();
            var curRow = new List<(CustomStashTabSlotDeclaration Decl, int Col, int Row, float W, float H)>();
            float curW = 0f;
            float curH = 0f;
            bool firstRowOfGroup = true;
            foreach (var entry in items)
            {
                float sw = entry.Decl.WidthCells * cellPx;
                float sh = entry.Decl.HeightCells * cellPx;
                float nextW = curRow.Count == 0 ? sw : curW + gapX + sw;
                if (curRow.Count > 0 && nextW > usableW)
                {
                    visualRows.Add((firstRowOfGroup && gi > 0, curW, curH, curRow));
                    firstRowOfGroup = false;
                    curRow = [];
                    curW = sw;
                    curH = sh;
                }
                else
                {
                    curW = nextW;
                    curH = Math.Max(curH, sh);
                }
                curRow.Add((entry.Decl, entry.Col, entry.Row, sw, sh));
            }
            if (curRow.Count > 0)
            {
                visualRows.Add((firstRowOfGroup && gi > 0, curW, curH, curRow));
            }
        }

        float totalH = 0f;
        for (int i = 0; i < visualRows.Count; i++)
        {
            if (i > 0)
            {
                totalH += visualRows[i].StartNewGroup ? groupGap : gapY;
            }
            totalH += visualRows[i].RowHeight;
        }

        // If the total layout is taller than usableH, scale cell size down slightly so all slots fit.
        if (totalH > usableH && totalH > 0f)
        {
            float scale = Math.Clamp(usableH / totalH, 0.5f, 1f);
            cellPx *= scale;
            gapX *= scale;
            gapY *= scale;
            groupGap *= scale;
            totalH = 0f;
            for (int i = 0; i < visualRows.Count; i++)
            {
                var row = visualRows[i];
                float rw = 0f;
                float rh = 0f;
                for (int j = 0; j < row.Items.Count; j++)
                {
                    var it = row.Items[j];
                    float nw = it.Decl.WidthCells * cellPx;
                    float nh = it.Decl.HeightCells * cellPx;
                    row.Items[j] = (it.Decl, it.Col, it.Row, nw, nh);
                    rw = j == 0 ? nw : rw + gapX + nw;
                    rh = Math.Max(rh, nh);
                }
                visualRows[i] = (row.StartNewGroup, rw, rh, row.Items);
                if (i > 0)
                {
                    totalH += row.StartNewGroup ? groupGap : gapY;
                }
                totalH += rh;
            }
        }

        float yCursor = Math.Max(pad, (effH - totalH) * 0.5f);
        var result = new List<CustomStashTabSlotLayout>(cells.Count);
        for (int i = 0; i < visualRows.Count; i++)
        {
            var row = visualRows[i];
            if (i > 0)
            {
                yCursor += row.StartNewGroup ? groupGap : gapY;
            }
            float xCursor = Math.Max(pad, (effW - row.RowWidth) * 0.5f);
            foreach (var it in row.Items)
            {
                float yCentered = yCursor + ((row.RowHeight - it.H) * 0.5f);
                result.Add(new CustomStashTabSlotLayout(
                    Key: it.Decl.Key,
                    BaseItemTypeId: it.Decl.BaseItemTypeId,
                    Group: it.Decl.Group ?? string.Empty,
                    Order: it.Decl.Order,
                    Col: it.Col,
                    Row: it.Row,
                    WidthCells: it.Decl.WidthCells,
                    HeightCells: it.Decl.HeightCells,
                    X: xCursor,
                    Y: yCentered,
                    CellSizePx: cellPx));
                xCursor += it.W + gapX;
            }
            yCursor += row.RowHeight;
        }

        return result;
    }

    private static bool TryAllocateCell(bool[,] occupied, int cols, int rows, int w, int h, out int outCol, out int outRow)
    {
        // Column-major order matches LocalExile's FreeCellIn fill order ((0,0), (0,1), ...).
        for (int c = 0; c <= cols - w; c++)
        {
            for (int r = 0; r <= rows - h; r++)
            {
                bool free = true;
                for (int dy = 0; dy < h && free; dy++)
                {
                    for (int dx = 0; dx < w; dx++)
                    {
                        if (occupied[c + dx, r + dy])
                        {
                            free = false;
                            break;
                        }
                    }
                }
                if (free)
                {
                    outCol = c;
                    outRow = r;
                    return true;
                }
            }
        }
        outCol = 0;
        outRow = 0;
        return false;
    }

    /// <summary>
    /// Renders a 100%-original procedural slate-teal engraved stone backdrop (RGBA32) with optional
    /// recessed dark-iron/subtle-gold bevelled sockets aligned behind every planned slot.
    /// </summary>
    public static byte[] RenderBackdropRgba32(
        int width,
        int height,
        IReadOnlyList<CustomStashTabSlotLayout>? slots,
        bool drawSlotSockets = true)
    {
        if (width <= 0 || width > DdsCodec.MaxTextureDimension)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }
        if (height <= 0 || height > DdsCodec.MaxTextureDimension)
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        byte[] rgba = new byte[checked((int)((long)width * height * 4L))];
        float invW = 1f / width;
        float invH = 1f / height;

        static float Hash2D(int ix, int iy)
        {
            unchecked
            {
                uint h = (uint)(ix * 374761393 + iy * 668265263);
                h = (h ^ (h >> 13)) * 1274126177u;
                return ((h ^ (h >> 16)) & 0xFFFFu) / 65535f;
            }
        }

        static float SmoothNoise(float u, float v, int period)
        {
            float px = u * period;
            float py = v * period;
            int x0 = ((int)MathF.Floor(px)) % period;
            int y0 = ((int)MathF.Floor(py)) % period;
            if (x0 < 0) x0 += period;
            if (y0 < 0) y0 += period;
            int x1 = (x0 + 1) % period;
            int y1 = (y0 + 1) % period;
            float fx = px - MathF.Floor(px);
            float fy = py - MathF.Floor(py);
            fx = fx * fx * (3f - 2f * fx);
            fy = fy * fy * (3f - 2f * fy);
            float n00 = Hash2D(x0, y0);
            float n10 = Hash2D(x1, y0);
            float n01 = Hash2D(x0, y1);
            float n11 = Hash2D(x1, y1);
            float nx0 = n00 + ((n10 - n00) * fx);
            float nx1 = n01 + ((n11 - n01) * fx);
            return nx0 + ((nx1 - nx0) * fy);
        }

        for (int y = 0; y < height; y++)
        {
            float v = y * invH;
            float dy = (v - 0.5f) * 2f;
            for (int x = 0; x < width; x++)
            {
                float u = x * invW;
                float dx = (u - 0.5f) * 2f;

                float distSq = (dx * dx * 0.85f) + (dy * dy * 0.72f);
                float vig = Math.Clamp(1f - (distSq * 0.55f), 0.28f, 1.0f);

                float n = (SmoothNoise(u, v, 4) * 0.5f)
                    + (SmoothNoise(u, v, 9) * 0.3f)
                    + (SmoothNoise(u, v, 19) * 0.2f);

                float d1 = MathF.Abs(((u + v) * 6f) - MathF.Round((u + v) * 6f));
                float d2 = MathF.Abs(((u - v) * 6f) - MathF.Round((u - v) * 6f));
                float etch = (d1 < 0.045f || d2 < 0.045f) ? (0.4f + (n * 0.6f)) : 0f;

                float grain = (Hash2D(x, y) - 0.5f) * 0.05f;
                float lum = Math.Clamp(0.30f + (n * 0.12f) + (etch * 0.06f) + grain, 0.14f, 0.60f) * vig;

                int idx = ((y * width) + x) * 4;
                rgba[idx] = (byte)Math.Clamp((int)(lum * 62f), 0, 255);
                rgba[idx + 1] = (byte)Math.Clamp((int)(lum * 94f), 0, 255);
                rgba[idx + 2] = (byte)Math.Clamp((int)(lum * 92f), 0, 255);
                rgba[idx + 3] = 255;
            }
        }

        if (drawSlotSockets && slots is { Count: > 0 })
        {
            foreach (CustomStashTabSlotLayout s in slots)
            {
                DrawRecessedSocket(
                    rgba, width, height,
                    (int)MathF.Floor(s.X),
                    (int)MathF.Floor(s.Y),
                    (int)MathF.Ceiling(s.WidthCells * s.CellSizePx),
                    (int)MathF.Ceiling(s.HeightCells * s.CellSizePx));
            }
        }

        return rgba;
    }

    private static void DrawRecessedSocket(byte[] rgba, int texW, int texH, int x0, int y0, int w, int h)
    {
        const int pad = 3;
        int lx = Math.Max(0, x0 - pad);
        int ly = Math.Max(0, y0 - pad);
        int rx = Math.Min(texW - 1, x0 + w + pad - 1);
        int by = Math.Min(texH - 1, y0 + h + pad - 1);

        for (int y = ly; y <= by; y++)
        {
            for (int x = lx; x <= rx; x++)
            {
                int idx = ((y * texW) + x) * 4;
                int distEdge = Math.Min(Math.Min(x - lx, rx - x), Math.Min(y - ly, by - y));
                if (distEdge == 0)
                {
                    // Outer dark bezel line.
                    rgba[idx] = 10;
                    rgba[idx + 1] = 12;
                    rgba[idx + 2] = 12;
                    rgba[idx + 3] = 255;
                }
                else if (distEdge == 1)
                {
                    // Subtle antique iron-bronze rim highlight.
                    bool topOrLeft = (y - ly == 1) || (x - lx == 1);
                    if (topOrLeft)
                    {
                        rgba[idx] = 44;
                        rgba[idx + 1] = 40;
                        rgba[idx + 2] = 32;
                    }
                    else
                    {
                        rgba[idx] = 74;
                        rgba[idx + 1] = 66;
                        rgba[idx + 2] = 52;
                    }
                    rgba[idx + 3] = 255;
                }
                else if (distEdge == 2)
                {
                    // Inner recessed bevel shadow.
                    rgba[idx] = 16;
                    rgba[idx + 1] = 18;
                    rgba[idx + 2] = 19;
                    rgba[idx + 3] = 255;
                }
                else
                {
                    // Deep dark well interior.
                    rgba[idx] = 7;
                    rgba[idx + 1] = 9;
                    rgba[idx + 2] = 10;
                    rgba[idx + 3] = 255;
                }
            }
        }
    }

    /// <summary>Encodes an RGBA32 backdrop buffer into PoE 3.29 paired DDS + DDS header bytes.</summary>
    public static void EncodeBackdropDds(byte[] rgba, int width, int height, out byte[] ddsBytes, out byte[] headerBytes) =>
        DdsCodec.EncodePoeRgba8Dds(rgba, width, height, out ddsBytes, out headerBytes);
}
