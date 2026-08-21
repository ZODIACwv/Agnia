using Agnia.Core;
using Agnia.Process;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace Agnia;

public partial class App : Application
{
    private void Application_Startup(object sender, StartupEventArgs e)
    {
        string[] args = [.. e.Args.Where(a => !string.IsNullOrWhiteSpace(a))];

        foreach (var arg in args)
            Console.WriteLine("arg log: " + arg);

        Console.WriteLine("Searching and preprocessing tracks...");
        
        if (args.Length > 0)
        {
            ConsoleHelper.TryAttachOrCreateConsole();
            ConsoleHelper.SetupForRussian();

            Console.WriteLine("\n");

            bool inPathSetted = false;
            bool outPathSetted = false;
            string inPath = string.Empty;
            string outPath = string.Empty;


            for (byte cursor = 0; cursor < args.Length; cursor++)
            {
                switch (args[cursor].ToLower())
                {
                    case "-i":
                        inPath = args[++cursor];
                        inPathSetted = true;
                        break;
                    case "-o":
                        outPath = args[++cursor];
                        outPathSetted = true;
                        break;
                    default:
                        if (!inPathSetted)
                        {
                            inPath = args[cursor]; 
                            inPathSetted = true;
                        }
                        else
                        {
                            outPath = args[cursor];
                            outPathSetted = true;
                        }

                        break;
                }
            }

            if (!inPathSetted || !Directory.Exists(inPath))
            {
                Console.WriteLine("input path not found");
                Environment.Exit(-1);
            }

            if (!Directory.Exists(outPath))
                Directory.CreateDirectory(outPath);

            if (!outPathSetted)
            {
                outPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CliMusicOutput");
                Console.WriteLine($"output path not found: the output will be written to \"{outPath}\"");
            }

            outPath = Path.Combine(outPath, "music.bin");

            Console.WriteLine($"Processing of directory \"{inPath}\" started.\n");

            foreach (var file in AudioCore.GenerateBinFile(inPath, outPath))
                Console.WriteLine(string.Join(':', file.Split(':')[..^1]));

            Console.WriteLine($"\nDirectory processing ended: .bin file saved to {outPath}\n");
            MessageBox.Show("Processing ended: bin file generated\n");
            Environment.Exit(0);
        }
    }
}
