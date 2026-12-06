using TF2.Descent.MapForge;
using SourceSharp.Host.Abstractions;

namespace TF2.Descent.MapForge.Tests;

/// <summary>
/// A linked level draws its turned rooms' faces from the front: every face's side flag agrees with the node it is
/// filed on, in both face lumps (the map tools' linker got it wrong for every turned room before MapTools 1.0.8; live
/// 2026-12-06 a hosted depth 1 showed the void through 409 faces). The map tools now write the flag and
/// <see cref="FaceSides.Fix"/> stays only as a guard, so the link's own flags are held at right: the guard sets none.
/// </summary>
public sealed class FaceSidesFacts
{
    static async Task<LevelFiles> LinkedSampleAsync()
    {
        var baked = await Samples.LitBakedAsync();
        var pack = Path.Combine(Samples.TempDir(), Samples.Library + ".roompack");
        File.Copy(baked.PackPath, pack);
        var request = new LinkRequest("tf2_descent-1-0000000000000007", 1, 0, 7, Samples.Library, pack, Samples.SampleLevelPlan(),
            Path.Combine(Path.GetDirectoryName(pack)!, "levels")) { Rooms = Samples.RoomInfos };
        return await new LinkedMapCompiler(new LinkSettings { Transitions = false }).LinkAsync(request);
    }

    [Fact]
    public async Task A_linked_level_files_no_face_on_the_wrong_side_of_its_node()
    {
        var files = await LinkedSampleAsync();

        Assert.Equal(0, FaceSides.Wrong(await File.ReadAllBytesAsync(files.Bsp)));
    }

    /// <summary>Read here, not by FaceSides: per face lump, the faces on their node's pair plane and how many of them say side 1.</summary>
    static (int OnPair, int Side1) PairFaces(byte[] bsp, int faceLump)
    {
        int Read(int at) => BitConverter.ToInt32(bsp, at);
        int faceOff = Read(8 + 16 * faceLump), faceLen = Read(8 + 16 * faceLump + 4);
        int nodeOff = Read(8 + 16 * 5), nodeLen = Read(8 + 16 * 5 + 4);
        int onPair = 0, side1 = 0;
        for (var n = 0; n < nodeLen / 32 && faceLen > 0; n++)
        {
            var plane = Read(nodeOff + n * 32);
            int first = BitConverter.ToUInt16(bsp, nodeOff + n * 32 + 24), num = BitConverter.ToUInt16(bsp, nodeOff + n * 32 + 26);
            for (var f = first; f < first + num; f++)
                if (BitConverter.ToUInt16(bsp, faceOff + f * 56) == (plane ^ 1))
                {
                    onPair++;
                    if (bsp[faceOff + f * 56 + 2] == 1) side1++;
                }
        }
        return (onPair, side1);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(58)]
    public async Task Every_face_on_its_nodes_pair_plane_says_side_1_in_both_face_lumps(int faceLump)
    {
        var files = await LinkedSampleAsync();

        var (onPair, side1) = PairFaces(await File.ReadAllBytesAsync(files.Bsp), faceLump);

        Assert.True(onPair > 0, $"the stimulus: lump {faceLump} holds faces on their node's pair plane");
        Assert.Equal(onPair, side1);
    }

    /// <summary>
    /// The map tools wrote every side flag, so the guard set none: a regression in the linker fails here rather than
    /// hiding behind <see cref="FaceSides.Fix"/> (the pair-plane fact below shows the sample has turned faces to get
    /// wrong).
    /// </summary>
    [Fact]
    public async Task The_map_tools_wrote_every_side_flag_so_the_guard_set_none()
    {
        var files = await LinkedSampleAsync();

        var line = Assert.Single(files.Log.Split('\n'), l => l.StartsWith("face sides: ", StringComparison.Ordinal));
        Assert.Equal(0, int.Parse(line.Split(' ')[2], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Fix_sets_a_face_on_its_nodes_pair_plane_to_side_1()
    {
        var files = await LinkedSampleAsync();
        var bsp = await File.ReadAllBytesAsync(files.Bsp);
        // Undo the link's fix on one LDR face that lies on its node's pair plane, then fix again.
        var at = FirstPairFace(bsp);
        bsp[at + 2] = 0;
        Assert.Equal(1, FaceSides.Wrong(bsp));

        FaceSides.Fix(bsp);

        Assert.Equal((0, (byte)1), (FaceSides.Wrong(bsp), bsp[at + 2]));
    }

    static int FirstPairFace(byte[] bsp)
    {
        int Read(int at) => BitConverter.ToInt32(bsp, at);
        int faceOff = Read(8 + 16 * FaceSides.Faces), nodeOff = Read(8 + 16 * FaceSides.Nodes), nodeLen = Read(8 + 16 * FaceSides.Nodes + 4);
        for (var n = 0; n < nodeLen / 32; n++)
        {
            var plane = Read(nodeOff + n * 32);
            int first = BitConverter.ToUInt16(bsp, nodeOff + n * 32 + 24), num = BitConverter.ToUInt16(bsp, nodeOff + n * 32 + 26);
            for (var f = first; f < first + num; f++)
                if (BitConverter.ToUInt16(bsp, faceOff + f * 56) == (plane ^ 1))
                    return faceOff + f * 56;
        }
        throw new InvalidOperationException("the sample level has no face on its node's pair plane");
    }
}
