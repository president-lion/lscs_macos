using Lightspeed.Testing;
using Lightspeed.Core;
using Srui.Core;
using Xunit;

namespace Lightspeed.Tests;

public sealed class SearchProviderTests
{
    private static ProgramDefinition Program(string name, bool userVisible = true) => new()
    {
        Name = name,
        UserVisible = userVisible,
        Build = _ => { },
    };

    [Fact]
    public void ProgramsHideInvisibleOnes()
    {
        var provider = new ProgramProvider(new[]
        {
            Program("Editor"),
            Program("Home", userVisible: false),
        });

        Assert.Equal("Editor", Assert.Single(provider.Search("e")).Title);
    }

    [Fact]
    public void ProgramsMatchByName()
    {
        var provider = new ProgramProvider(new[] { Program("Editor"), Program("Player") });
        var results = provider.Search("edi").ToList();

        var result = Assert.Single(results);
        Assert.Equal("program", result.Category);
        Assert.Equal(new SearchAction.Spawn("Editor"), result.Action);
        Assert.True(result.Score > Fuzzy.SubstringTier);
    }

    private static StartMenuCatalogue StartMenu(params StartMenuEntry[] entries)
    {
        var catalogue = new StartMenuCatalogue(() => entries);
        catalogue.Refresh();
        return catalogue;
    }

    [Theory]
    [InlineData("Calculator", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", true)]
    [InlineData("Word", "Microsoft.Office.WINWORD.EXE.15", true)]
    [InlineData("Google Chrome", "Chrome", true)]
    [InlineData("7-Zip File Manager", @"{6D809377-6AF0-444B-8957-A3773F02200E}\7-Zip\7zFM.exe", true)]
    [InlineData("Event Viewer", @"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\eventvwr.msc", true)]
    [InlineData("Balatro", "steam://rungameid/2379780", true)]
    [InlineData("7-Zip Help", @"{6D809377-6AF0-444B-8957-A3773F02200E}\7-Zip\7-zip.chm", false)]
    [InlineData("Node.js website", "https://nodejs.org/", false)]
    [InlineData("Acer Assist on Store", "ms-windows-store://pdp/?PFN=Acer", false)]
    [InlineData("OpenVPN Log File Directory", @"{6D809377-6AF0-444B-8957-A3773F02200E}\OpenVPN\log", false)]
    [InlineData("Uninstall Mudlet", @"C:\Mudlet\uninstall.exe", false)]
    public void AStartMenuEntryIsAProgramByItsId(string name, string id, bool isProgram)
    {
        Assert.Equal(isProgram, new StartMenuEntry(name, id).IsProgram);
    }

    [Fact]
    public void TheStartMenuListsProgramsAndTheRestApart()
    {
        var provider = new StartMenuProvider(StartMenu(
            new StartMenuEntry("PuTTY", "SimonTatham.PuTTY"),
            new StartMenuEntry("PuTTY Manual", TestPaths.Native(@"C:\PuTTY\putty.chm")),
            new StartMenuEntry("Zoom", "zoom.us.Zoom")));

        var results = provider.Search("putty").OrderByDescending(r => r.Score).ToList();

        Assert.Equal(new[] { "PuTTY", "PuTTY Manual" }, results.Select(r => r.Title));
        Assert.Equal("external program", results[0].Category);
        Assert.Equal(new SearchAction.LaunchApp("SimonTatham.PuTTY"), results[0].Action);
        Assert.Equal("start menu various", results[1].Category);
        Assert.Equal(new SearchAction.LaunchApp(TestPaths.Native(@"C:\PuTTY\putty.chm")), results[1].Action);
    }

    [Fact]
    public void TheStartMenuIsSilentUntilItHasBeenListed()
    {
        var catalogue = new StartMenuCatalogue(
            () => new[] { new StartMenuEntry("PuTTY", "SimonTatham.PuTTY") });

        Assert.Empty(new StartMenuProvider(catalogue).Search("putty"));
        catalogue.Refresh();
        Assert.Single(new StartMenuProvider(catalogue).Search("putty"));
    }

    [Fact]
    public void ALightspeedProgramOutranksAStartMenuOneOfTheSameName()
    {
        using var session = new SearchSession(new ISearchProvider[]
        {
            new ProgramProvider(new[] { Program("Terminal") }),
            new StartMenuProvider(StartMenu(
                new StartMenuEntry("Terminal", "Microsoft.WindowsTerminal_8wekyb3d8bbwe!App"))),
        });

        session.SetQuery("term");

        Assert.Equal(
            new[] { "program", "external program" }, session.Results.Select(r => r.Category));
    }

    [Fact]
    public void ALearnedStartMenuPickIsRebuiltWhileTheMenuStillListsIt()
    {
        var learned = new LearnedChoices(() => 1);
        learned.Learn("pu", new SearchResult(
            SearchKeys.ForApp("SimonTatham.PuTTY"), "PuTTY", "external program", 1,
            new SearchAction.LaunchApp("SimonTatham.PuTTY")));
        var listed = new[] { new StartMenuEntry("PuTTY", "SimonTatham.PuTTY") };
        var catalogue = new StartMenuCatalogue(() => listed);
        var provider = new LearnedProvider(
            learned, Array.Empty<ProgramDefinition>(), startMenu: catalogue);

        // Not listed yet: presumed there.
        Assert.Equal(
            new SearchAction.LaunchApp("SimonTatham.PuTTY"),
            Assert.Single(provider.Search("pu")).Action);

        catalogue.Refresh();
        Assert.True(Assert.Single(provider.Search("pu")).Score >= SearchScoring.LearnedTier);
        Assert.Equal("external program", Assert.Single(provider.Search("pu")).Category);

        listed = Array.Empty<StartMenuEntry>();
        catalogue.Refresh();
        Assert.Equal("unavailable", Assert.Single(provider.Search("pu")).Category);
    }

    [Fact]
    public void RecentsMatchByDisplayNameNewestFirst()
    {
        var recency = new RecencyService(() => 1);
        recency.Touch(TestPaths.Native(@"C:\old.txt"), false);
        recency.Touch(TestPaths.Native(@"C:\docs"), true);
        recency.Touch(TestPaths.Native(@"C:\new.txt"), false);
        var provider = new RecentProvider(recency);

        var results = provider.Search("txt").ToList();
        Assert.Equal(new[] { "new.txt", "old.txt" }, results.Select(r => r.Title));
        Assert.Equal("recent file", results[0].Category);
        Assert.Equal("docs", Assert.Single(provider.Search("docs")).Title);
        Assert.Equal("recent folder", Assert.Single(provider.Search("docs")).Category);
    }

    [Fact]
    public void FrequentsScoreByFrecency()
    {
        var recency = new RecencyService(() => 1);
        recency.Touch(TestPaths.Native(@"C:\a.txt"), false);
        recency.Touch(TestPaths.Native(@"C:\a.txt"), false);
        recency.Touch(TestPaths.Native(@"C:\b.txt"), false);
        var provider = new FrequentProvider(recency);

        var results = provider.Search("txt").ToList();
        Assert.Equal(2, results.Count);
        var a = results.First(r => r.Title == "a.txt");
        var b = results.First(r => r.Title == "b.txt");
        Assert.True(a.Score > b.Score);
    }

    [Fact]
    public void LearnedPicksSurfaceAboveEverythingForTheirQuery()
    {
        var learned = new LearnedChoices(() => 1);
        learned.Learn("no", new SearchResult(
            SearchKeys.ForProgram("Notes"), "Notes", "program", 1,
            new SearchAction.Spawn("Notes")));
        var provider = new LearnedProvider(learned, new[] { Program("Notes") });

        var result = Assert.Single(provider.Search("no"));
        Assert.True(result.Score >= SearchScoring.LearnedTier);
        Assert.Equal(new SearchAction.Spawn("Notes"), result.Action);
        Assert.Empty(provider.Search("other"));
    }

    [Fact]
    public void LearnedPathsOpenWithTheCasingTheyWerePickedIn()
    {
        var learned = new LearnedChoices(() => 1);
        learned.Learn("ev", new SearchResult(
            SearchKeys.ForPath(TestPaths.Native(@"C:\Music\Everything [Live].opus")),
            "Everything [Live].opus", "recent file", 1,
            new SearchAction.OpenPath(TestPaths.Native(@"C:\Music\Everything [Live].opus"))));
        var provider = new LearnedProvider(
            learned, Array.Empty<ProgramDefinition>(), pathExists: _ => true);

        var result = Assert.Single(provider.Search("ev"));
        Assert.Equal(
            new SearchAction.OpenPath(TestPaths.Native(@"C:\Music\Everything [Live].opus")),
            result.Action);
    }

    [Fact]
    public void LearnedPathsGoneFromDiskBecomeUnavailable()
    {
        var learned = new LearnedChoices(() => 1);
        learned.Learn("n", new SearchResult(
            SearchKeys.ForPath(TestPaths.Native(@"C:\gone.txt")), "gone.txt", "recent file", 1,
            new SearchAction.OpenPath(TestPaths.Native(@"C:\gone.txt"))));
        var provider = new LearnedProvider(
            learned, Array.Empty<ProgramDefinition>(), pathExists: _ => false);

        var result = Assert.Single(provider.Search("n"));
        Assert.Null(result.Action);
        Assert.Equal("unavailable", result.Category);
    }

    [Fact]
    public void ALearnedRemotePathIsPresumedAvailable()
    {
        // No network call per keystroke: the open says so if it is gone.
        var learned = new LearnedChoices(() => 1);
        learned.Learn("n", new SearchResult(
            SearchKeys.ForPath("nas:/notes.txt"), "notes.txt", "recent file", 1,
            new SearchAction.OpenPath("nas:/notes.txt")));
        var provider = new LearnedProvider(
            learned, Array.Empty<ProgramDefinition>(), pathExists: _ => false);

        var result = Assert.Single(provider.Search("n"));
        Assert.Equal(new SearchAction.OpenPath("nas:/notes.txt"), result.Action);
        Assert.Equal("recent file", result.Category);
    }
}
