namespace MareSynchronos.PlayerData.Pairs;

[Flags]
internal enum CharacterDataParts
{
    None = 0,
    FileReplacements = 1,
    Manipulation = 2,
    Glamourer = 4,
    CustomizePlus = 8,
    Heels = 16,
    Honorific = 32,
    Moodles = 64,
    Loci = 128,
    PetNames = 256,
    Penumbra = FileReplacements | Manipulation,
    Appearance = Penumbra | Glamourer | CustomizePlus | Heels,
    All = Appearance | Honorific | Moodles | Loci | PetNames
}
