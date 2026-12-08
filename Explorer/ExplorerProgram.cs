using System.Text.Json.Serialization;
using Lightspeed.Core;
using Lightspeed.Files;
using Srui;

[assembly: ProgramAssembly(typeof(Lightspeed.Explorer.ExplorerEntry))]

namespace Lightspeed.Explorer;

public sealed class ExplorerSettings
{
    public string LastFolder { get; set; } = "";
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(ExplorerSettings))]
public sealed partial class ExplorerJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Explorer - the file browser: one directory pane plus the shared
/// file vocabulary it carries. Activating a file routes through the
/// shell (recency, overrides, registry, chooser); Shift+Enter forces
/// the chooser. The last folder persists, and a launch argument naming
/// a directory wins over it.
/// </summary>
public sealed class ExplorerEntry : IProgramEntry
{
    /// <inheritdoc/>
    public IEnumerable<ProgramDefinition> Programs(ProgramServices services) =>
        new[] { ExplorerProgram.Create(services.Index) };
}

public static class ExplorerProgram
{
    public static ProgramDefinition Create(FileIndexService index) => new()
    {
        Name = "Explorer",
        SettingsKey = "explorer",
        // The folder program. Others that take a folder - a player
        // opening one as a playlist - sit below, whatever order they
        // loaded in.
        Capabilities = new Capability[] { new Capability.OpensFolders(Priority: 1) { Remote = true } },
        Build = context => Build(context, index),
    };

    private static void Build(ProgramContext context, FileIndexService index)
    {
        var shell = context.Shell;
        var app = context.App;
        var settings = context.Settings(ExplorerJsonContext.Default.ExplorerSettings);

        var pane = new DirectoryPane(app, index, StartDirectory(context.Argument, settings),
            shell.Bindings)
        {
            EnterOnFolder = FolderActivation.Descend,
            BundlesAreFiles = true,
        };

        pane.FileActivated += path => shell.OpenPath(path, isDirectory: Executables.IsAppBundle(path, isDirectory: true));
        pane.OpenWithRequested += path =>
            OpenWithDialog.Push(app, shell, path, shell.IsDirectory(path));
        pane.DirectoryChanged += directory =>
        {
            shell.Recency.Touch(directory, isDirectory: true);
            settings.LastFolder = directory;
            context.Hosted.Name = TaskName(directory);
        };

        // The task is named for its folder, which tells two Explorers
        // apart wherever tasks are listed. The pane keeps the name too:
        // inside the program nothing else says it. So an arrival that
        // spoke the task's name has said the pane's.
        context.Hosted.Name = TaskName(pane.CurrentDirectory);
        context.Arrived = nameHeard =>
        {
            if (nameHeard)
                pane.Suppress(Fields.Name);
        };
    }

    private static string TaskName(string directory) =>
        $"{Drives.DisplayName(directory)}, Explorer";

    private static string StartDirectory(string? argument, ExplorerSettings settings) =>
        FileDialogs.StartFolder(argument, settings.LastFolder, FileDialogs.Documents);
}
