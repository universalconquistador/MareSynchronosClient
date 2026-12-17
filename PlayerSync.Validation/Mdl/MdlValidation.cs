using Lumina.Data.Parsing;
using System.Runtime.InteropServices;

namespace PlayerSync.Validation.Mdl;

public static class MdlValidation
{
    public static readonly ValidationMessage MDL000A = new(nameof(MDL000A), "MDL runtime data invalid", "The model header or runtime data extends past its container.", MessageLevel.Crash);
    public static readonly ValidationMessage MDL000B = new(nameof(MDL000B), "MDL version unsupported", "This MDL version cannot be checked by the validation.", MessageLevel.Warning);
    public static readonly ValidationMessage MDL001A = new(nameof(MDL001A), "MDL submesh bone map invalid", "The bone map or its padding cannot be read within the model runtime data.", MessageLevel.Crash);

    private const uint V5 = 0x01000005;
    private const uint V6 = 0x01000006;
    private const int FileHeaderSize = 0x44;
    private const int ModelHeaderSize = 0x38;

    public static IEnumerable<ValidationMessage> ValidateMdlFile(byte[] fileData)
    {
        if (fileData.Length < FileHeaderSize)
        {
            yield return MDL000A;
            yield break;
        }

        var version = BitConverter.ToUInt32(fileData, 0);
        if (version is not (V5 or V6))
        {
            yield return MDL000B;
            yield break;
        }

        long runtimeStart = FileHeaderSize + (long)BitConverter.ToUInt32(fileData, 4);
        var runtimeSize = BitConverter.ToUInt32(fileData, 8);
        if (runtimeSize < 8 || runtimeStart + runtimeSize > fileData.Length)
        {
            yield return MDL000A;
            yield break;
        }

        var runtime = fileData.AsSpan((int)runtimeStart, (int)runtimeSize);
        long headerOffset = 8L + BitConverter.ToUInt32(runtime[4..]); // Skip the string table.
        if (headerOffset + ModelHeaderSize > runtime.Length)
        {
            yield return MDL000A;
            yield break;
        }

        var header = runtime[(int)headerOffset..];
        var model = MemoryMarshal.Read<MdlStructs.ModelHeader>(header);

        // Follow the game's declared table sizes. V6 stores the aligned bone index count in Unknown7.
        long mapOffset = headerOffset + ModelHeaderSize + model.ElementIdCount * 32 + (model.ExtraLodEnabled ? 300 : 180)
            + model.MeshCount * 36 + model.AttributeCount * 4 + model.TerrainShadowMeshCount * 20
            + model.SubmeshCount * 16 + model.TerrainShadowSubmeshCount * 12
            + (model.MaterialCount + model.BoneCount) * 4
            + (version == V5 && model.BoneTableCount != 0 ? model.BoneTableCount * 132 : model.BoneTableCount * 4 + model.Unknown7 * 2)
            + model.ShapeCount * 16 + model.ShapeMeshCount * 12 + model.ShapeValueCount * 4;
        if (mapOffset + sizeof(uint) > runtime.Length)
        {
            yield return MDL001A;
            yield break;
        }

        var mapSize = BitConverter.ToUInt32(runtime[(int)mapOffset..]);
        // The map contains 16-bit indices. Two optional sections precede the padding byte.
        long paddingOffset = mapOffset + sizeof(uint) + mapSize + model.Unknown6 * 32 + BitConverter.ToUInt32(header[0x30..]) * 16L;
        if ((mapSize & 1) != 0 || paddingOffset >= runtime.Length || paddingOffset + 1 + runtime[(int)paddingOffset] > runtime.Length)
        {
            yield return MDL001A;
            yield break;
        }
    }
}