using Login38.Interop;
using Microsoft.Extensions.Logging;

namespace Login38.Patching.Patches;

/// <summary>
/// Widens the client's fixed pool of PNG surfaces.
/// </summary>
/// <remarks>
/// <para>
/// The surface manager pre-allocates its whole pool during startup: one array of 1564
/// pointers, then a loop that constructs a surface into every slot. Three constants
/// describe that pool — the allocation size, the construction loop's bound and the
/// teardown loop's bound. Servers that add art run out of slots long before they run out
/// of anything else.
/// </para>
/// <para>
/// The construction loop runs from the CRT's initialiser list, so this only works inside
/// the same narrow window as the protection bypass: after decryption, before the client's
/// own startup gets that far. Later, the client has already built its 1564 surfaces and
/// the edit has no effect.
/// </para>
/// <para>
/// <b>The teardown loop is left at 1564, deliberately.</b> It runs once, when the client
/// exits, and it is reached whether or not the pool was widened in time. Widened over a
/// pool that had already been built, it read past the end of the array and called through
/// whatever was there: seven crash dumps out of seven stopped at index 1564, and the
/// player saw the game crash on every exit. Left alone it is always inside the array. If
/// the pool was widened, the surfaces past 1564 are not destroyed one by one, and the
/// process ending a moment later reclaims them.
/// </para>
/// </remarks>
public sealed class PngLimitPatch : IGamePatch
{
    /// <summary>How many surfaces the client was built with.</summary>
    private const uint OriginalLimit = 0x61C;

    /// <summary>Four bytes per pointer in the array.</summary>
    private const uint BytesPerSlot = 4;

    /// <summary>
    /// Roughly what one surface costs before any pixels are loaded, used only to report
    /// what the new pool is worth in memory.
    /// </summary>
    private const uint BytesPerSurface = 36;

    /// <summary>
    /// Not configurable, and not meant to be. The cost of a slot is a few dozen bytes, so
    /// the pool is sized to be beyond what any server will use rather than tuned.
    /// </summary>
    private const uint TargetLimit = 100_000;

    private readonly ILogger<PngLimitPatch> _logger;

    public PngLimitPatch(ILogger<PngLimitPatch> logger) => _logger = logger;

    /// <inheritdoc/>
    public string Name => "png-limit";

    /// <inheritdoc/>
    public PatchPhase Phase => PatchPhase.Startup;

    /// <inheritdoc/>
    public bool ShouldApply(GamePatchContext context) => true;

    /// <inheritdoc/>
    public void Apply(GamePatchContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var limit = BitConverter.GetBytes(TargetLimit);
        var originalLimit = BitConverter.GetBytes(OriginalLimit);
        var allocation = BitConverter.GetBytes(TargetLimit * BytesPerSlot);
        var originalAllocation = BitConverter.GetBytes(OriginalLimit * BytesPerSlot);

        // The allocation goes first, so a client that dies part-way through is left with
        // an array bigger than the loop that fills it rather than smaller.
        var sites = new[]
        {
            // push size / call malloc / add esp, 4
            Rewrite(context, "68 {0} E8 ?? ?? ?? ?? 83 C4 04",
                "the surface array allocation", 1, originalAllocation, allocation),

            // mov [ebp-0x10], edx / cmp [ebp-0x10], limit / jge
            Rewrite(context, "89 55 F0 81 7D F0 {0} 7D",
                "the surface construction loop", 6, originalLimit, limit),
        };

        var effective = sites.Count(s => s.Effective);

        // Partial application is the dangerous outcome, not merely the useless one: a
        // wider construction loop over the original array writes past its end.
        if (effective != sites.Length)
        {
            throw new GameProcessException(
                $"Only {effective} of {sites.Length} PNG pool sites could be patched; the allocation " +
                "and the loop that fills it have to move together.");
        }

        _logger.LogInformation(
            "PNG surface pool raised to {Limit} (about {Cost} KB)",
            TargetLimit, TargetLimit * BytesPerSurface / 1024);
    }

    private SiteEdit Rewrite(
        GamePatchContext context,
        string template,
        string description,
        int immediateOffset,
        ReadOnlySpan<byte> original,
        ReadOnlySpan<byte> replacement)
    {
        var edit = CodeEdit.ReplaceImmediate(
            context, template, description, immediateOffset, original, replacement);

        _logger.LogDebug("{Description}: {Status} at {Address}", description, edit.Status, edit.Address);
        return edit;
    }
}
