using Dalamud.Plugin.Services;
using Lumina.Data;
using Lumina.Data.Files;
using System.Runtime.InteropServices;
using System.Text;

namespace MareSynchronos.Interop.GameModel;

[StructLayout(LayoutKind.Auto)]
public readonly record struct Prop(ushort Set, ushort Body, ushort Variant)
{
    public string[] ResolvePaths(IDataManager dataManager, Func<string, string> resolvePath, byte material, string? manipulations)
    {
        var root = $"chara/weapon/w{Set:D4}/obj/body/b{Body:D4}";
        var modelPath = $"{root}/model/w{Set:D4}b{Body:D4}.mdl";
        if (material == 0)
        {
            var (variant, fallback) = string.IsNullOrEmpty(manipulations) ? default : PenumbraMetadata.GetWeaponMaterials(manipulations, Set, Body, Variant);
            if (variant.HasValue)
            {
                material = variant.Value;
            }
            else if (dataManager.GetFile<ImcFile>($"{root}/b{Body:D4}.imc") is { } imc)
            {
                material = Variant > 0 && Variant <= imc.Count ? imc.GetVariant(Variant - 1).MaterialId : fallback ?? imc.GetDefaultVariant().MaterialId;
            }
        }

        // Follow the observed model's own references, including vanilla parents and textures outside the model folder
        HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
        var data = Read<FileResource>(modelPath);
        foreach (var offset in MdlFile.GetMaterialNameOffsets(data.DataSpan, out var strings))
        {
            var name = ReadString(strings, offset).TrimStart('/');
            var file = Read<MtrlFile>($"{root}/material/v{material:D4}/{name}");
            foreach (var entry in file.TextureOffsets) // hunting for the tex
            {
                var path = ReadString(file.Strings, entry.Offset);
                if (path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                {
                    Resolve((entry.Flags & 0x8000) == 0 ? path : path.Insert(path.LastIndexOf('/') + 1, "--"));
                }
            }
        }

        return [.. paths];

        string Resolve(string path)
        {
            var resolved = resolvePath(path);
            if (!string.Equals(path, resolved, StringComparison.OrdinalIgnoreCase))
            {
                paths.Add(path);
            }

            return resolved;
        }

        T Read<T>(string path) where T : FileResource, new()
        {
            var resolved = Resolve(path);

            return (Path.IsPathRooted(resolved) ? dataManager.GameData.GetFileFromDisk<T>(resolved, path) : dataManager.GetFile<T>(resolved)) ?? throw new FileNotFoundException(path);
        }

        static string ReadString(ReadOnlySpan<byte> buffer, int offset)
        {
            var text = buffer[offset..];

            return Encoding.UTF8.GetString(text[..text.IndexOf((byte)0)]);
        }
    }
}
