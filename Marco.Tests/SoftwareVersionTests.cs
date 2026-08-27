using Marco.Core.Inventory;
using Xunit;

namespace Marco.Tests;

public class SoftwareVersionTests
{
    [Theory]
    [InlineData("1", new[] { 1 })]
    [InlineData("2019.1", new[] { 2019, 1 })]
    [InlineData("24.09", new[] { 24, 9 })]
    [InlineData("11.0.23.4", new[] { 11, 0, 23, 4 })]
    [InlineData("  11.0.23.4  ", new[] { 11, 0, 23, 4 })]
    [InlineData("11.0.23.4 (x64)", new[] { 11, 0, 23, 4 })]   // trailing junk is ignored
    [InlineData("1.2.3.4-r2", new[] { 1, 2, 3, 4 })]           // dpkg/apk revision suffix
    [InlineData("v3.14", new[] { 3, 14 })]                     // leading v, when a digit follows
    [InlineData("1.2.", new[] { 1, 2 })]                       // trailing dot ends the run
    [InlineData("1..2", new[] { 1 })]                          // a dot not followed by a digit ends the run
    [InlineData("1:2.5.1-5.1build1", new[] { 2, 5, 1 })]       // Debian epoch: the "1:" is not the version
    [InlineData("1:1.3.0-2build2", new[] { 1, 3, 0 })]
    [InlineData("12:4.0", new[] { 4, 0 })]                     // multi-digit epoch
    [InlineData("2.5:1", new[] { 2, 5 })]                      // not an epoch (non-digit before the colon)
    public void TryParse_ReadsTheLeadingNumericRun(string text, int[] expected)
    {
        Assert.True(SoftwareVersion.TryParse(text, out var parts));
        Assert.Equal(expected, parts);
    }

    [Theory]
    [InlineData((string?)null)] // cast: a bare null would bind to the params array itself, not to one argument
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("latest")]
    [InlineData("v")]
    [InlineData(".5")]
    [InlineData("beta 2")]
    public void TryParse_RejectsAnythingWithoutALeadingNumber(string? text)
    {
        Assert.False(SoftwareVersion.TryParse(text, out var parts));
        Assert.Empty(parts);
    }

    [Fact]
    public void TryParse_SaturatesAbsurdlyLongNumbers()
    {
        Assert.True(SoftwareVersion.TryParse("99999999999999999999.1", out var parts));
        Assert.Equal(int.MaxValue, parts[0]);
        Assert.Equal(1, parts[1]);
    }

    [Theory]
    [InlineData("11", "11.0.0", 0)]        // shorter side zero-padded
    [InlineData("11.0.0", "11", 0)]
    [InlineData("1.9", "1.10", -1)]        // numeric, not lexicographic
    [InlineData("1.10", "1.9", 1)]
    [InlineData("2.0", "10.0", -1)]
    [InlineData("11.0.23.4 (x64)", "11.0.23.4", 0)]
    public void TryCompare_IsComponentWise(string a, string b, int expected)
    {
        Assert.True(SoftwareVersion.TryCompare(a, b, out var result));
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("latest", "1.0")]
    [InlineData("1.0", "latest")]
    [InlineData(null, "1.0")]
    public void TryCompare_FailsWhenEitherSideIsNotAVersion(string? a, string? b)
    {
        Assert.False(SoftwareVersion.TryCompare(a, b, out var result));
        Assert.Equal(0, result); // and does NOT report "equal" as if it had compared them
    }

    [Theory]
    [InlineData(VersionOperator.LessThan, "120", "119.5", true)]
    [InlineData(VersionOperator.LessThan, "120", "120", false)]
    [InlineData(VersionOperator.LessOrEqual, "120", "120", true)]
    [InlineData(VersionOperator.Equal, "120.0", "120", true)]
    [InlineData(VersionOperator.GreaterOrEqual, "120", "120.0.1", true)]
    [InlineData(VersionOperator.GreaterThan, "120", "120", false)]
    [InlineData(VersionOperator.GreaterThan, "120", "121", true)]
    public void Satisfies_HonoursEachOperator(VersionOperator op, string operand, string version, bool expected)
        => Assert.Equal(expected, SoftwareVersion.Satisfies(version, op, operand));

    [Fact]
    public void Satisfies_AnyMatchesEvenAnUnparseableVersion()
        => Assert.True(SoftwareVersion.Satisfies("latest", VersionOperator.Any, null));

    [Fact]
    public void Epoch_DoesNotMasqueradeAsTheVersion()
    {
        // Found against real dpkg data: without stripping the epoch, "libatm1t64 1:2.5.1-5.1build1" parsed as
        // version 1 and turned up under "version < 2", which is the opposite of the truth.
        Assert.False(SoftwareVersion.Satisfies("1:2.5.1-5.1build1", VersionOperator.LessThan, "2"));
        Assert.True(SoftwareVersion.Satisfies("1:2.5.1-5.1build1", VersionOperator.GreaterThan, "2"));
        Assert.True(SoftwareVersion.TryCompare("1:2.5.1", "2.5.1", out var c) && c == 0);
    }

    [Fact]
    public void Satisfies_AnActiveFilterNeverMatchesAnUnparseableVersion()
    {
        Assert.False(SoftwareVersion.Satisfies("latest", VersionOperator.LessThan, "120"));
        Assert.False(SoftwareVersion.Satisfies(null, VersionOperator.LessThan, "120"));
        // A half-typed operand excludes everything rather than matching everything.
        Assert.False(SoftwareVersion.Satisfies("119", VersionOperator.LessThan, "v"));
    }

    [Fact]
    public void Symbol_RendersTheOperator()
    {
        Assert.Equal("<", SoftwareVersion.Symbol(VersionOperator.LessThan));
        Assert.Equal(">=", SoftwareVersion.Symbol(VersionOperator.GreaterOrEqual));
        Assert.Equal("", SoftwareVersion.Symbol(VersionOperator.Any));
    }
}
