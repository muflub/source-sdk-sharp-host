using System.Buffers.Binary;

namespace TF2.Descent.MapForge;

/// <summary>
/// A linked level's turned rooms drawn from the front. The engine files every world face on the BSP node whose
/// plane it lies on and draws it only when the eye is on the side its flag names: side 0 faces the way the node's
/// plane does, side 1 the other way (vbsp writes face plane == node plane with side 0, or the node plane's pair with
/// side 1). The map tools' <c>LevelLinker</c> before MapTools 1.0.8 (map tools 35984c3) got the flag wrong for every
/// face of a room the layout turns (90, 180, 270): the face's own plane faced into the room, its flag said the other
/// way, so the engine culled it from inside the room and the void showed through (live 2026-12-06, a hosted depth 1:
/// 409 of 2,993 node faces, every one in a turned room; white under HDR, black in LDR).
/// <para>
/// The linker now writes the flag, so against current map tools <see cref="Fix"/> changes nothing; it stays as a
/// guard because the host builds against whatever checkout <c>roots.props</c> names (no version pin; the Makefile's
/// default is the shared sibling checkout, which may lag), and a level linked by older tools would otherwise ship its
/// turned rooms drawn from behind. <see cref="PackLinker"/> logs how many faces it set; <c>FaceSidesFacts</c> holds
/// that at 0, so a regression in the map tools fails the host's suite instead of hiding behind the guard. Both face
/// lumps are covered (LDR, and HDR, which an HDR client draws from). Faces are fixed-size records, so the file is
/// patched in place and no lump moves.
/// </para>
/// </summary>
public static class FaceSides
{
    public const int Faces = 7, Nodes = 5, FacesHdr = 58;
    const int FaceSize = 56, NodeSize = 32, SideAt = 2;

    /// <summary>The faces of <paramref name="bsp"/> whose side flag disagrees with their node, over both face lumps.</summary>
    public static int Wrong(byte[] bsp) => Walk(bsp, fix: false);

    /// <summary>Sets every face's side flag from its node (0 on the node's plane, 1 on its pair), in place; answers how many changed.</summary>
    public static int Fix(byte[] bsp) => Walk(bsp, fix: true);

    static (int Offset, int Length) Lump(byte[] bsp, int index)
    {
        var at = 8 + 16 * index;
        var off = BinaryPrimitives.ReadInt32LittleEndian(bsp.AsSpan(at));
        var len = BinaryPrimitives.ReadInt32LittleEndian(bsp.AsSpan(at + 4));
        var fourCc = BinaryPrimitives.ReadInt32LittleEndian(bsp.AsSpan(at + 12));
        if (fourCc != 0)
            throw new InvalidDataException($"lump {index} is compressed; the face sides read plain lumps only");
        if (off < 0 || len < 0 || off + len > bsp.Length)
            throw new InvalidDataException($"lump {index} runs outside the file");
        return (off, len);
    }

    static int Walk(byte[] bsp, bool fix)
    {
        ArgumentNullException.ThrowIfNull(bsp);
        if (bsp.Length < 8 + 16 * 64 || bsp[0] != 'V' || bsp[1] != 'B' || bsp[2] != 'S' || bsp[3] != 'P')
            throw new InvalidDataException("not a BSP");
        var (nodeOff, nodeLen) = Lump(bsp, Nodes);
        if (nodeLen % NodeSize != 0)
            throw new InvalidDataException("the node lump is not a whole number of records");
        var changed = 0;
        foreach (var lump in (ReadOnlySpan<int>)[Faces, FacesHdr])
        {
            var (faceOff, faceLen) = Lump(bsp, lump);
            if (faceLen == 0)
                continue;
            if (faceLen % FaceSize != 0)
                throw new InvalidDataException($"face lump {lump} is not a whole number of records");
            var count = faceLen / FaceSize;
            for (var n = 0; n < nodeLen / NodeSize; n++)
            {
                var node = bsp.AsSpan(nodeOff + n * NodeSize);
                var plane = BinaryPrimitives.ReadInt32LittleEndian(node);
                int first = BinaryPrimitives.ReadUInt16LittleEndian(node[24..]), num = BinaryPrimitives.ReadUInt16LittleEndian(node[26..]);
                for (var f = first; f < first + num && f < count; f++)
                {
                    var at = faceOff + f * FaceSize;
                    int facePlane = BinaryPrimitives.ReadUInt16LittleEndian(bsp.AsSpan(at));
                    int want = facePlane == plane ? 0 : facePlane == (plane ^ 1) ? 1 : -1;
                    if (want < 0 || bsp[at + SideAt] == want)
                        continue;
                    changed++;
                    if (fix)
                        bsp[at + SideAt] = (byte)want;
                }
            }
        }
        return changed;
    }
}
