using Xunit;

namespace VideoSqueeze.Tests;

public class SeriesMemoryTests
{
    [Fact]
    public void SurvivesARestart_AndKeepsOnlyRecentScores()
    {
        SeriesMemory.FilePath = Path.Combine(Path.GetTempPath(), $"vs-series-{Guid.NewGuid():N}.json");
        try
        {
            var a = SeriesMemory.Load();
            a.Qualities["k"] = 28;
            for (int i = 0; i < 30; i++) a.AddScore("k", 90 + i * 0.1);
            a.Save();

            var b = SeriesMemory.Load();
            Assert.Equal(28, b.Qualities["k"]);
            Assert.Equal(20, b.SpotScores["k"].Count);
            Assert.Equal(92.9, b.SpotScores["k"][^1], 3);
        }
        finally { File.Delete(SeriesMemory.FilePath); }
    }

    [Fact]
    public void UnreadableFile_StartsEmpty()
    {
        SeriesMemory.FilePath = Path.Combine(Path.GetTempPath(), $"vs-series-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(SeriesMemory.FilePath, "{ not json");
            Assert.Empty(SeriesMemory.Load().Qualities);
        }
        finally { File.Delete(SeriesMemory.FilePath); }
    }
}
