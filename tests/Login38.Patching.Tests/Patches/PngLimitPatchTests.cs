using Login38.Core.Servers;
using Login38.Interop;
using Login38.Patching.Patches;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Login38.Patching.Tests.Patches;

/// <summary>
/// Runs the patched lookup rather than only reading it back.
/// </summary>
/// <remarks>
/// The stand-in holds the client's own instructions for the lookup and for the loop body the
/// patch learns the allocator and constructor from. Those two are replaced by a few bytes
/// that count what they were asked for.
/// </remarks>
public sealed unsafe class PngLimitPatchTests
{
    private const int Limit = 1564;

    private const int LookupAt = 0x000;

    /// <summary>The lookup's limit check, past the prologue below.</summary>
    private const int CheckAt = LookupAt + 0x09;

    private const int RefusalAt = CheckAt + 0x20;

    private const int ConstructionAt = 0x100;

    private const int AllocatorAt = 0x200;

    private const int ConstructorAt = 0x240;

    private const int CounterAt = 0x300;

    /// <summary>The original table's one interesting slot, and the object that points at it.</summary>
    private const int ManagerAt = 0x310;

    private const int SurfacesAt = 0x400;

    private const int TableAt = 0x1000;

    private const int Size = 0x4000;

    /// <summary>What the stand-in returns where the client would show an error and quit.</summary>
    private const int Refused = 0x0BAD;

    private static PngLimitPatch Patch() => new(NullLogger<PngLimitPatch>.Instance);

    /// <summary>Lays the client's code out in executable memory in this process.</summary>
    private sealed class Client : IDisposable
    {
        public Client(bool withConstruction = true)
        {
            Process = RemoteProcess.Open((uint)Environment.ProcessId);
            Base = Process.AllocateExecutable(Size);

            Process.WriteCode(Base + LookupAt, new ShellcodeBuilder(Base + LookupAt)
                .Bytes([0x55, 0x8B, 0xEC, 0x83, 0xEC, 0x4C])        // push ebp / mov ebp, esp / sub esp, 0x4C
                .Bytes([0x89, 0x4D, 0xB4])                          // mov [ebp-0x4C], ecx
                .Bytes([0x81, 0x7D, 0x08, 0x1C, 0x06, 0x00, 0x00])  // cmp [ebp+8], 0x61C
                .Bytes([0x7D, 0x17])                                // jge refuse
                .Bytes([0x8B, 0x45, 0xB4, 0x83, 0x38, 0x00])        // mov eax, [ebp-0x4C] / cmp [eax], 0
                .Bytes([0x74, 0x0F])                                // je refuse
                .Bytes([0x8B, 0x4D, 0xB4, 0x8B, 0x11])              // mov ecx, [ebp-0x4C] / mov edx, [ecx]
                .Bytes([0x8B, 0x45, 0x08, 0x8B, 0x04, 0x82])        // mov eax, [ebp+8] / mov eax, [edx+eax*4]
                .Bytes([0xEB, 0x13, 0xEB, 0x00])                    // jmp exit / jmp
                .Bytes([0x8B, 0x4D, 0x08, 0x51])                    // refuse: mov ecx, [ebp+8] / push ecx
                .PushImm32(0x1234)                                  // push format
                .AddEsp(8)
                .MovEax(Refused)
                .Bytes([0x8B, 0xE5, 0x5D])                          // exit: mov esp, ebp / pop ebp
                .RetAndPop(4)
                .Build());

            if (withConstruction)
            {
                Process.WriteCode(Base + ConstructionAt, new ShellcodeBuilder(Base + ConstructionAt)
                    .Bytes([0x89, 0x55, 0xF0, 0x81, 0x7D, 0xF0, 0x1C, 0x06, 0x00, 0x00, 0x7D, 0x4F, 0x6A, 0x20])
                    .CallTo(Base + AllocatorAt)
                    .Bytes([0x83, 0xC4, 0x04, 0x89, 0x45, 0xE4, 0xC7, 0x45, 0xFC, 0x00, 0x00, 0x00, 0x00])
                    .Bytes([0x83, 0x7D, 0xE4, 0x00, 0x74, 0x11, 0x8B, 0x45, 0xF0, 0x50, 0x8B, 0x4D, 0xE4])
                    .CallTo(Base + ConstructorAt)
                    .Build());
            }

            // Counts itself, then hands out the next thirty-two bytes. Wrecks the registers a
            // caller may not rely on, the way a real one is entitled to.
            Process.WriteCode(Base + AllocatorAt, new ShellcodeBuilder(Base + AllocatorAt)
                .Bytes([0xFF, 0x05]).Dword((Base + CounterAt).Value) // inc [counter]
                .MovEaxFrom(Base + CounterAt)
                .Bytes([0xC1, 0xE0, 0x05])                          // shl eax, 5
                .AddEax((Base + SurfacesAt).Value)
                .MovEcx(0xCCCCCCCC)
                .MovEdx(0xDDDDDDDD)
                .Ret()
                .Build());

            // Records the image number at +8, as the client's constructor does.
            Process.WriteCode(Base + ConstructorAt, new ShellcodeBuilder(Base + ConstructorAt)
                .Bytes([0x8B, 0xC1, 0x8B, 0x54, 0x24, 0x04])        // mov eax, ecx / mov edx, [esp+4]
                .Bytes([0x89, 0x50, 0x08])                          // mov [eax+8], edx
                .MovEcx(0xCCCCCCCC)
                .MovEdx(0xDDDDDDDD)
                .RetAndPop(4)
                .Build());

            Process.Write(Base + ManagerAt, (Base + TableAt).Value);
            Process.Write(Base + TableAt + 7 * 4, 0x00C0FFEEu);
        }

        public RemoteProcess Process { get; }

        public GameAddress Base { get; }

        public int Built => Process.Read<int>(Base + CounterAt);

        public GamePatchContext NewContext() => new(
            Process, AppContext.BaseDirectory, new AuxConfig(), new ServerInfo("test", "127.0.0.1", 2000),
            Base, Base + Size);

        /// <summary>Asks the lookup for a surface, as the client does.</summary>
        public int Lookup(int image) =>
            ((delegate* unmanaged[Thiscall]<nint, int, int>)(nint)(Base + LookupAt).Value)(
                (nint)(Base + ManagerAt).Value, image);

        public int ImageOf(int surface) => Process.Read<int>(new GameAddress((uint)surface) + 8);

        public void Dispose() => Process.Dispose();
    }

    // The stand-in has to behave like the client before it says anything about the patch.
    [Fact]
    public void TheUnpatchedLookupRefusesEverythingPastItsLimit()
    {
        if (!SyntheticClient.Supported)
        {
            return;
        }

        using var client = new Client();

        client.Lookup(7).ShouldBe(0x00C0FFEE);
        client.Lookup(Limit).ShouldBe(Refused);
    }

    [Theory]
    [InlineData(Limit)]
    [InlineData(5000)]
    [InlineData(99_999)]
    public void ServesAnImagePastTheOriginalLimit(int image)
    {
        if (!SyntheticClient.Supported)
        {
            return;
        }

        using var client = new Client();
        Patch().Apply(client.NewContext());

        var surface = client.Lookup(image);

        surface.ShouldNotBe(Refused);
        client.ImageOf(surface).ShouldBe(image);
    }

    // The client keeps the pixels on the surface, so asking twice has to give the same one.
    [Fact]
    public void BuildsEachSurfaceOnce()
    {
        if (!SyntheticClient.Supported)
        {
            return;
        }

        using var client = new Client();
        Patch().Apply(client.NewContext());

        var first = client.Lookup(2000);
        var second = client.Lookup(2001);

        client.Lookup(2000).ShouldBe(first);
        client.Lookup(2001).ShouldBe(second);
        second.ShouldNotBe(first);
        client.Built.ShouldBe(2);
    }

    [Fact]
    public void LeavesTheOriginalImagesToTheOriginalTable()
    {
        if (!SyntheticClient.Supported)
        {
            return;
        }

        using var client = new Client();
        Patch().Apply(client.NewContext());

        client.Lookup(7).ShouldBe(0x00C0FFEE);
        client.Built.ShouldBe(0);
    }

    [Fact]
    public void StillRefusesWhatIsPastTheNewLimit()
    {
        if (!SyntheticClient.Supported)
        {
            return;
        }

        using var client = new Client();
        Patch().Apply(client.NewContext());

        client.Lookup(100_000).ShouldBe(Refused);
        client.Lookup(int.MaxValue).ShouldBe(Refused);
        client.Built.ShouldBe(0);
    }

    // The same branch is where the client goes when its own table does not exist.
    [Fact]
    public void StillRefusesAnOriginalImageWhenThereIsNoTable()
    {
        if (!SyntheticClient.Supported)
        {
            return;
        }

        using var client = new Client();
        Patch().Apply(client.NewContext());
        client.Process.Write(client.Base + ManagerAt, 0u);

        client.Lookup(7).ShouldBe(Refused);
        client.Built.ShouldBe(0);
    }

    [Fact]
    public void RunningTwiceIsHarmless()
    {
        if (!SyntheticClient.Supported)
        {
            return;
        }

        using var client = new Client();
        Patch().Apply(client.NewContext());
        var hook = client.Process.ReadBytes(client.Base + RefusalAt, 5);
        var surface = client.Lookup(3000);

        Patch().Apply(client.NewContext());

        client.Process.ReadBytes(client.Base + RefusalAt, 5).ShouldBe(hook);
        client.Lookup(3000).ShouldBe(surface);
    }

    // The loop that builds the original table and the one that destroys it stay at 1564:
    // widening the second is what crashed the game every time it closed.
    [Fact]
    public void LeavesTheOriginalTablesLoopsAlone()
    {
        if (!SyntheticClient.Supported)
        {
            return;
        }

        using var client = new Client();
        var before = client.Process.ReadBytes(client.Base + ConstructionAt, 0x32);

        Patch().Apply(client.NewContext());

        client.Process.ReadBytes(client.Base + ConstructionAt, 0x32).ShouldBe(before);
    }

    [Fact]
    public void LeavesAnUnfamiliarClientUntouched()
    {
        if (!SyntheticClient.Supported)
        {
            return;
        }

        using var client = new Client(withConstruction: false);
        var before = client.Process.ReadBytes(client.Base + LookupAt, 0x40);

        Should.Throw<GameProcessException>(() => Patch().Apply(client.NewContext()));

        client.Process.ReadBytes(client.Base + LookupAt, 0x40).ShouldBe(before);
    }
}
