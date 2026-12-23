using MareSynchronos.API.Data;
using MareSynchronos.API.Data.Enum;

namespace MareSynchronos.PlayerData.Pairs;

internal static class CharacterDataExtensions
{
    // shared fields are read only after the update leaves the queue
    internal static CharacterData WithAddon(this CharacterData source, AddonPlugin plugin, CharacterData update) => new()
    {
        FileReplacements = source.FileReplacements,
        ManipulationData = source.ManipulationData,
        GlamourerData = source.GlamourerData,
        CustomizePlusData = source.CustomizePlusData,
        HeelsData = plugin == AddonPlugin.Heels ? update.HeelsData : source.HeelsData,
        HonorificData = plugin == AddonPlugin.Honorific ? update.HonorificData : source.HonorificData,
        MoodlesData = plugin == AddonPlugin.Moodles ? update.MoodlesData : source.MoodlesData,
        LociData = plugin == AddonPlugin.Loci ? update.LociData : source.LociData,
        PetNamesData = plugin == AddonPlugin.PetNames ? update.PetNamesData : source.PetNamesData
    };

    internal static (PlayerChanges Change, CharacterDataParts Part, string Data) GetAddon(this CharacterData source, AddonPlugin plugin) => plugin switch
    {
        AddonPlugin.Heels => (PlayerChanges.Heels, CharacterDataParts.Heels, source.HeelsData),
        AddonPlugin.Honorific => (PlayerChanges.Honorific, CharacterDataParts.Honorific, source.HonorificData),
        AddonPlugin.Moodles => (PlayerChanges.Moodles, CharacterDataParts.Moodles, source.MoodlesData),
        AddonPlugin.Loci => (PlayerChanges.Loci, CharacterDataParts.Loci, source.LociData.GetValueOrDefault(ObjectKind.Player, string.Empty)),
        AddonPlugin.PetNames => (PlayerChanges.PetNames, CharacterDataParts.PetNames, source.PetNamesData),
        _ => throw new ArgumentOutOfRangeException(nameof(plugin))
    };
}
