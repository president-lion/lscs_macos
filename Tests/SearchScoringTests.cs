using Lightspeed.Testing;
using Lightspeed.Core;
using Srui.Core;
using Xunit;

namespace Lightspeed.Tests;

/// <summary>Match quality itself is SRUI's (<see cref="Fuzzy"/>, tested
/// there). What is Lightspeed's is that its bonuses fit inside SRUI's
/// rules, and what the user sees when they do.</summary>
public sealed class SearchScoringTests
{
    [Fact]
    public void CategoryBonusesReorderOnlyWithinAMatchKind()
    {
        Assert.True(SearchScoring.ProgramBonus + SearchScoring.MaxLaunchBonus
            < Fuzzy.BonusLimit);
        Assert.True(SearchScoring.RecentBonus < Fuzzy.BonusLimit);
        Assert.True(SearchScoring.FrequentBonus + SearchScoring.MaxFrecencyBonus
            < Fuzzy.BonusLimit);
    }

    [Fact]
    public void TheLearnedTierSitsAboveAnyMatch()
    {
        Assert.True(SearchScoring.LearnedTier
            > Fuzzy.SubstringTier + Fuzzy.PrefixBonus + Fuzzy.DetailLimit + Fuzzy.BonusLimit);
    }

    [Fact]
    public void AFolderTheQueryStartsOutranksAProgramMatchingMidWord()
    {
        // "c": the recent root C:\ begins with it; Wick merely contains
        // it. The program bonus must not decide that.
        var recency = new RecencyService(() => 1);
        recency.Touch(TestPaths.Native(@"C:\"), true);
        var wick = new ProgramDefinition { Name = "Wick", Build = _ => { } };
        using var session = new SearchSession(new ISearchProvider[]
        {
            new ProgramProvider(new[] { wick }),
            new RecentProvider(recency),
        });

        session.SetQuery("c");
        Assert.Equal(new[] { TestPaths.Native(@"C:\"), "Wick" }, session.Results.Select(r => r.Title));

        // Matched equally well, the folder just used comes first: a
        // program's bonus sits inside the range recency covers.
        recency.Touch(TestPaths.Native(@"C:\work"), true);
        session.SetQuery("w");
        Assert.Equal(new[] { "work", "Wick" }, session.Results.Select(r => r.Title));
    }

    [Fact]
    public void AProgramNobodyStartsYieldsToAFileInUse()
    {
        Assert.True(SearchScoring.ExternalProgramBonus < SearchScoring.ProgramBonus);
        Assert.True(SearchScoring.ProgramBonus < SearchScoring.FrequentBonus);
        // A scattered match's detail can outweigh the bonus, so a file
        // matched much better than a program is not held under it.
        Assert.True(SearchScoring.ProgramBonus < Fuzzy.DetailLimit);
    }

    [Fact]
    public void FrecencyEarnsMostEarlyAndNeverMoreThanTheHeadroom()
    {
        Assert.Equal(0, SearchScoring.Frecency(0, 600));
        Assert.Equal(200, SearchScoring.Frecency(5, 600));
        Assert.Equal(300, SearchScoring.Frecency(10, 600));
        Assert.Equal(450, SearchScoring.Frecency(30, 600));
        Assert.True(SearchScoring.Frecency(1_000_000, 600) < 600);
    }

    [Fact]
    public void AProgramStartedByNameClimbsPastAFileOpenedOnce()
    {
        // "w": Wick and work.txt both start with it. Opened once, the
        // file is ahead of a program never started; a few launches in,
        // the program is ahead of the file.
        var recency = new RecencyService(() => 1);
        recency.Touch(TestPaths.Native(@"C:\work.txt"), false);
        var wick = new ProgramDefinition { Name = "Wick", Build = _ => { } };
        using var session = new SearchSession(new ISearchProvider[]
        {
            new ProgramProvider(new[] { wick }, recency),
            new FrequentProvider(recency),
        });

        session.SetQuery("w");
        Assert.Equal(new[] { "work.txt", "Wick" }, session.Results.Select(r => r.Title));

        for (var launch = 0; launch < 8; launch++)
            recency.TouchLaunch(SearchKeys.ForProgram("Wick"));
        session.SetQuery("w");
        Assert.Equal(new[] { "Wick", "work.txt" }, session.Results.Select(r => r.Title));
    }
}
