#if SMAPI_FOR_ANDROID
using System.IO;
using System.Xml.Serialization;
using StardewModdingAPI.Framework.ModLoading.Rewriters;
using StardewValley;
using StardewValley.Quests;
using StardewValley.SaveSerialization;

namespace StardewModdingAPI.AndroidRuntime.Compat.Shims;

/// <summary>Bridges desktop <see cref="SaveGame"/> serializer fields and folder helpers to Android's <see cref="SaveSerializer"/>.</summary>
public class SaveGameCompat : SaveGame, IRewriteFacade
{
    public static void ensureFolderStructureExists()
    {
        string folderName = FilterFileName(Game1.GetSaveGameName()) + "_" + Game1.uniqueIDForThisGame;
        Directory.CreateDirectory(Path.Combine(StardewValley.Program.GetSavesFolder(), folderName));
    }

    public static bool IsNewGameSaveNameCollision(string save_name)
        => SaveGame.IsNewGameSaveNameCollision(save_name, StardewValley.Program.GetSavesFolder());

    public static System.Collections.Generic.IEnumerator<int> getLoadEnumerator(string file)
        => SaveGame.getLoadEnumerator(file, loadEmergencySave: false, loadBackupSave: false);

    public static XmlSerializer serializer
    {
        get => SaveSerializer.GetSerializer(typeof(SaveGame));
        set { }
    }

    public static XmlSerializer farmerSerializer
    {
        get => SaveSerializer.GetSerializer(typeof(Farmer));
        set { }
    }

    public static XmlSerializer locationSerializer
    {
        get => SaveSerializer.GetSerializer(typeof(GameLocation));
        set { }
    }

    public static XmlSerializer descriptionElementSerializer
    {
        get => SaveSerializer.GetSerializer(typeof(DescriptionElement));
        set { }
    }

    public static XmlSerializer legacyDescriptionElementSerializer
    {
        get => SaveSerializer.GetSerializer(typeof(DescriptionElement));
        set { }
    }
}
#endif
