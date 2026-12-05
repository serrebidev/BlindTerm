using BlindTerm.Core.Pty;

namespace BlindTerm.Tests;

public class ProgramVersionTests
{
    [Theory]
    [InlineData("1.19.6", 1)]
    [InlineData("opencode v2.4.3\r\n", 2)]
    [InlineData("opencode v12.0.0", 12)]
    [InlineData("usage: opencode [file]", null)]
    [InlineData("", null)]
    public void ReadsTheMajorVersion(string output, int? expected)
        => Assert.Equal(expected, ProgramVersion.ParseMajor(output));

    [Fact]
    public void AsksTheProgramAndAsksAgainOnceItIsReplaced()
    {
        string shim = Path.Combine(Path.GetTempPath(), $"blindterm {Guid.NewGuid():N}.cmd");
        try
        {
            File.WriteAllText(shim, "@echo 1.19.6\r\n");
            Assert.Equal(1, ProgramVersion.Major(shim));

            File.WriteAllText(shim, "@echo opencode v2.4.3\r\n");
            File.SetLastWriteTimeUtc(shim, DateTime.UtcNow.AddMinutes(1));
            Assert.Equal(2, ProgramVersion.Major(shim));
        }
        finally { File.Delete(shim); }
    }

    [Fact]
    public void AProgramThatIsNotThereHasNoVersion()
        => Assert.Null(ProgramVersion.Major("blindterm-no-such-program"));

    [Fact]
    public void AProgramThatDoesNotAnswerIsAskedAgain()
    {
        string shim = Path.Combine(Path.GetTempPath(), $"blindterm {Guid.NewGuid():N}.cmd");
        try
        {
            // Says nothing that reads as a version: a non-answer, not knowledge.
            File.WriteAllText(shim, "@echo starting up\r\n");
            Assert.Null(ProgramVersion.Major(shim));
            DateTime written = File.GetLastWriteTimeUtc(shim);

            // The same file, unchanged on disk, answers this time -- the way a program
            // that was merely slow to start does at the next launch.
            File.WriteAllText(shim, "@echo opencode v2.4.3\r\n");
            File.SetLastWriteTimeUtc(shim, written);
            Assert.Equal(2, ProgramVersion.Major(shim));
        }
        finally { File.Delete(shim); }
    }
}
