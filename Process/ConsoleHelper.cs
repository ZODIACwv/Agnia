using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Agnia.Process;

public static class ConsoleHelper
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);
    private const int ATTACH_PARENT_PROCESS = -1;

    [DllImport("kernel32.dll")]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll")]
    private static extern bool FreeConsole();

    public static bool TryAttachOrCreateConsole()
    {
        if (AttachConsole(ATTACH_PARENT_PROCESS))
        {
            Console.WriteLine("Attached to parent console");
            return true;
        }

        if (AllocConsole())
        {
            Console.WriteLine("Created new console");
            return true;
        }

        return false;
    }

    public static void SetupForRussian()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        var ru = new CultureInfo("ru-RU");
        CultureInfo.CurrentCulture = ru;
        CultureInfo.CurrentUICulture = ru;
        Thread.CurrentThread.CurrentCulture = ru;
        Thread.CurrentThread.CurrentUICulture = ru;
    }
}
