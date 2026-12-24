using Login38.Interop;
using Microsoft.Extensions.Logging;

namespace Login38.Patching.Patches;

/// <summary>
/// Lets the client use PNG images past the 1564 it was built with.
/// </summary>
/// <remarks>
/// <para>
/// The client keeps one table of 1564 PNG surfaces, built before its own startup code runs,
/// and one function that turns an image number into a surface. Every reader goes through
/// that function. Asked for a number past the end, it shows "Png Resource Error" and ends
/// the game.
/// </para>
/// <para>
/// This used to widen the table where it is built. That needs the edit to land in the
/// moment between the client unpacking itself and its initialisers running, and it was
/// always late: the table stayed at 1564, and the function's own limit was never raised at
/// all. So the limit never moved.
/// </para>
/// <para>
/// Now only the function's out-of-range branch is taken over. The numbers it would have
/// refused are served from a second table, which this launcher allocates and the client
/// fills one surface at a time, the first time each is asked for, with its own allocator
/// and constructor on its own thread. Nothing depends on when this lands, the original
/// table is not touched, and the loop that destroys it when the game closes still walks the
/// 1564 surfaces it always did.
/// </para>
/// </remarks>
public sealed class PngLimitPatch : IGamePatch
{
    /// <summary>How many surfaces the client was built with.</summary>
    internal const uint OriginalLimit = 0x61C;

    /// <summary>
    /// Not configurable, and not meant to be. A number nobody uses costs four bytes, so the
    /// limit is beyond what any server will ship rather than tuned.
    /// </summary>
    internal const uint TargetLimit = 100_000;

    /// <summary>Four bytes per pointer in the table.</summary>
    private const int BytesPerSlot = 4;

    private const int CaveSize = 128;

    /// <summary>
    /// The function that turns an image number into a surface, from its limit check up to
    /// the branch taken when the number is out of range.
    /// </summary>
    /// <remarks>
    /// <c>cmp [ebp+8], 0x61C / jge fail / mov eax, [this] / cmp [eax], 0 / je fail /
    /// mov ecx, [this] / mov edx, [ecx] / mov eax, [ebp+8] / mov eax, [edx+eax*4] /
    /// jmp exit / jmp</c>.
    /// </remarks>
    private const string LookupSignature =
        "81 7D 08 1C 06 00 00 7D 17 8B 45 ?? 83 38 00 74 0F 8B 4D ?? 8B 11 8B 45 08 8B 04 82 EB ?? EB ??";

    /// <summary>Where the function's exit displacement is, and the byte it counts from.</summary>
    private const int ExitDisplacementAt = 0x1D;

    /// <summary>
    /// The out-of-range branch: <c>mov ecx, [ebp+8] / push ecx / push format</c>, nine bytes.
    /// </summary>
    private const int RefusalAt = 0x20;

    private const int RefusalSize = 9;

    /// <summary>
    /// The body of the loop that built the original table: the call that allocates one
    /// surface and the call that constructs it.
    /// </summary>
    /// <remarks>
    /// The limit is a wildcard because an earlier launcher may have rewritten it.
    /// </remarks>
    private const string ConstructionSignature =
        "89 55 F0 81 7D F0 ?? ?? ?? ?? 7D ?? 6A 20 E8 ?? ?? ?? ?? 83 C4 04 89 45 ?? C7 45 FC 00 00 00 00 " +
        "83 7D ?? 00 74 ?? 8B 45 ?? 50 8B 4D ?? E8 ?? ?? ?? ??";

    private const int AllocatorCallAt = 0x0E;

    private const int ConstructorCallAt = 0x2D;

    private const byte SurfaceSize = 0x20;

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

        var process = context.Process;
        var lookup = Locate(context, LookupSignature, "the PNG surface lookup");
        var refusal = lookup + RefusalAt;

        if (InlineHook.IsInstalledAt(process, refusal))
        {
            _logger.LogDebug("The PNG surface lookup at {Address} is already diverted", refusal);
            return;
        }

        var replaced = process.ReadBytes(refusal, RefusalSize);

        if (replaced is not [0x8B, 0x4D, 0x08, 0x51, 0x68, ..])
        {
            throw new GameProcessException(
                $"The PNG surface lookup at {lookup} does not refuse a number the way this patch expects.");
        }

        var construction = Locate(context, ConstructionSignature, "the PNG surface construction loop");

        var site = new LookupSite(
            Exit: lookup + ExitDisplacementAt + 1 + process.Read<sbyte>(lookup + ExitDisplacementAt),
            Refusal: refusal + RefusalSize,
            RefusalFormat: BitConverter.ToUInt32(replaced, 5),
            Allocator: CallTarget(process, construction + AllocatorCallAt),
            Constructor: CallTarget(process, construction + ConstructorCallAt));

        // Fresh pages are zero, which is what an entry nobody has asked for yet looks like.
        var table = process.AllocateData((int)TargetLimit * BytesPerSlot);
        var cave = process.AllocateExecutable(CaveSize);
        var shellcode = BuildShellcode(cave, site, table);

        if (shellcode.Length > CaveSize)
        {
            throw new GameProcessException(
                $"The PNG lookup shellcode is {shellcode.Length} bytes but the cave is {CaveSize}.");
        }

        process.WriteCode(cave, shellcode);

        // Last, so nothing can reach the cave before it is written. Without suspending the
        // client, unlike the other detours: the branch this replaces ends the game, so there
        // is no thread inside it that is coming back out.
        context.Image.Apply(process, refusal, InlineHook.BuildJump(refusal, cave));

        _logger.LogInformation(
            "PNG images past {Original} are served up to {Limit}, through a cave at {Cave}",
            OriginalLimit, TargetLimit, cave);
    }

    private static GameAddress Locate(GamePatchContext context, string signature, string description) =>
        context.Image.FindOnly(BytePattern.Parse(signature), description)
        ?? throw new GameProcessException($"Could not find {description}; this client does not match any known layout.");

    /// <summary>Where a <c>call rel32</c> goes.</summary>
    private static GameAddress CallTarget(RemoteProcess process, GameAddress call) =>
        call + 5 + process.Read<int>(call + 1);

    /// <summary>
    /// Assembles the replacement for the out-of-range branch.
    /// </summary>
    /// <remarks>
    /// Entered by a jump, so <c>ebp</c> is still the function's frame and the image number is
    /// its argument at <c>[ebp+8]</c>. The function returns its answer in <c>eax</c>, and
    /// <c>ecx</c> and <c>edx</c> are scratch at this point. The comparisons are unsigned, so a
    /// negative number is refused as it was before. A number below the original limit also
    /// arrives here when the original table does not exist, and is refused as well.
    /// </remarks>
    internal static byte[] BuildShellcode(GameAddress cave, LookupSite site, GameAddress table)
    {
        var code = new ShellcodeBuilder(cave);

        code.Bytes([0x8B, 0x45, 0x08]);                            // mov eax, [ebp+8]
        code.CmpEax(OriginalLimit);
        var belowRange = code.ShortJump(0x72);                     // jb refuse
        code.CmpEax(TargetLimit);
        var aboveRange = code.ShortJump(0x73);                     // jae refuse

        code.Bytes([0x8B, 0x04, 0x85]).Dword(table.Value);         // mov eax, [table+eax*4]
        code.TestEaxEax();
        var missing = code.ShortJumpIfZero();
        code.JumpTo(site.Exit);

        code.MarkLabel(missing);
        code.PushImm8(SurfaceSize).CallTo(site.Allocator).AddEsp(4);
        code.TestEaxEax();
        var outOfMemory = code.ShortJumpIfZero();
        code.Bytes([0xFF, 0x75, 0x08]);                            // push [ebp+8]
        code.Bytes([0x8B, 0xC8]);                                  // mov ecx, eax
        code.CallTo(site.Constructor);                             // returns the surface, pops its argument
        code.Bytes([0x8B, 0x55, 0x08]);                            // mov edx, [ebp+8]
        code.Bytes([0x89, 0x04, 0x95]).Dword(table.Value);         // mov [table+edx*4], eax
        code.JumpTo(site.Exit);

        code.MarkLabel(belowRange);
        code.MarkLabel(aboveRange);
        code.MarkLabel(outOfMemory);
        code.Bytes([0x8B, 0x4D, 0x08]).PushEcx();                  // what the jump here replaced
        code.PushImm32(site.RefusalFormat);
        code.JumpTo(site.Refusal);

        return code.Build();
    }

    /// <param name="Exit">Where the function goes with its answer in <c>eax</c>.</param>
    /// <param name="Refusal">The out-of-range branch, past the part that was replaced.</param>
    /// <param name="RefusalFormat">The message format that part pushed.</param>
    /// <param name="Allocator">The client's allocator: cdecl, one size.</param>
    /// <param name="Constructor">The surface's constructor: thiscall, one image number.</param>
    internal readonly record struct LookupSite(
        GameAddress Exit, GameAddress Refusal, uint RefusalFormat, GameAddress Allocator, GameAddress Constructor);
}
