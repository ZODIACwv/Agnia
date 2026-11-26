using System.IO;

namespace Agnia.Core;

public static class AppStorage
{
    public static string Root { get; } = CreateRoot();

    private static string CreateRoot()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Path.GetDirectoryName(local) ?? local;
        string root = Path.Combine(appData, "LocalLow", "AuroraWV", "Agnia");
        Directory.CreateDirectory(root);
        return root;
    }
}
