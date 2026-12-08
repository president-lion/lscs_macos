using Lightspeed.Testing;
using Lightspeed.Core;
using Xunit;

namespace Lightspeed.Tests;

public sealed class LearnedChoicesTests
{
    private int _today = 1000;
    private LearnedChoices NewChoices() => new(() => _today);

    private static SearchResult PathResult(string path) => new(
        SearchKeys.ForPath(path), Path.GetFileName(path), "file", 1,
        new SearchAction.OpenPath(path));

    private static SearchResult ProgramResult(string name) => new(
        SearchKeys.ForProgram(name), name, "program", 1, new SearchAction.Spawn(name));

    [Fact]
    public void LearnsAndRecallsByNormalizedQuery()
    {
        var learned = NewChoices();
        learned.Learn("  My   NOTES ", PathResult(TestPaths.Native(@"C:\notes.txt")));

        var picks = learned.For("my notes");
        Assert.Equal(SearchKeys.ForPath(TestPaths.Native(@"C:\notes.txt")), Assert.Single(picks).Key);
    }

    [Fact]
    public void RepeatPicksCountUpAndOrderFirst()
    {
        var learned = NewChoices();
        learned.Learn("n", PathResult(TestPaths.Native(@"C:\a.txt")));
        learned.Learn("n", PathResult(TestPaths.Native(@"C:\b.txt")));
        learned.Learn("n", PathResult(TestPaths.Native(@"C:\b.txt")));

        var picks = learned.For("n");
        Assert.Equal(2, picks[0].Count);
        Assert.Equal(SearchKeys.ForPath(TestPaths.Native(@"C:\b.txt")), picks[0].Key);
    }

    [Fact]
    public void ADifferentCasingOfTheSamePathIsTheSamePickAndTakesItsSpelling()
    {
        var learned = NewChoices();
        learned.Learn("n", PathResult(TestPaths.Native(@"c:\notes.txt")));
        learned.Learn("n", PathResult(TestPaths.Native(@"C:\Notes.txt")));

        var pick = Assert.Single(learned.For("n"));
        Assert.Equal(2, pick.Count);
        Assert.Equal(SearchKeys.ForPath(TestPaths.Native(@"C:\Notes.txt")), pick.Key);
        Assert.Equal("Notes.txt", pick.Title);
    }

    [Fact]
    public void UnusedEntriesExpire()
    {
        var learned = NewChoices();
        learned.Learn("n", PathResult(TestPaths.Native(@"C:\a.txt")));
        _today += LearnedChoices.ExpiryDays + 1;
        Assert.Empty(learned.For("n"));
    }

    [Fact]
    public void PicksPerQueryAreCapped()
    {
        var learned = NewChoices();
        for (var i = 0; i < LearnedChoices.MaxPerQuery + 3; i++)
            learned.Learn("n", PathResult(TestPaths.Native($@"C:\{i}.txt")));
        Assert.Equal(LearnedChoices.MaxPerQuery, learned.For("n").Count);
    }

    [Fact]
    public void UnlearnableKeysAreIgnored()
    {
        var learned = NewChoices();
        learned.Learn("n", new SearchResult("weird:thing", "thing", "misc", 1, null));
        Assert.Empty(learned.For("n"));
    }

    [Fact]
    public void EmptyQueriesLearnNothing()
    {
        var learned = NewChoices();
        learned.Learn("   ", PathResult(TestPaths.Native(@"C:\a.txt")));
        Assert.Empty(learned.For(""));
    }

    [Fact]
    public void SettingsRoundTripPreservesPicksAndDropsExpired()
    {
        var learned = NewChoices();
        learned.Learn("keep", ProgramResult("Editor"));
        var settings = learned.ToSettings();
        settings.Entries.Add(new LearnedEntry
        {
            Query = "stale",
            Key = SearchKeys.ForPath(TestPaths.Native(@"C:\old.txt")),
            Title = "old.txt",
            Category = "file",
            Count = 5,
            LastDay = _today - LearnedChoices.ExpiryDays - 10,
        });

        var restored = LearnedChoices.FromSettings(settings, () => _today);

        Assert.Equal("Editor", Assert.Single(restored.For("keep")).Title);
        Assert.Empty(restored.For("stale"));
    }
}
