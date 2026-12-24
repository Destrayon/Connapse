using Connapse.Core.Utilities;
using FluentAssertions;

namespace Connapse.Core.Tests.Utilities;

[Trait("Category", "Unit")]
public class UtcTimeTests
{
    private static readonly DateTime Noon = new(2026, 7, 1, 12, 0, 0, DateTimeKind.Unspecified);

    [Fact]
    public void From_Null_IsNull() => UtcTime.From(null).Should().BeNull();

    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Unspecified)]
    public void From_UtcOrNoTimeZone_KeepsTheClockTimeAsUtc(DateTimeKind kind)
    {
        DateTime utc = UtcTime.From(DateTime.SpecifyKind(Noon, kind))!.Value;

        utc.Should().Be(Noon);
        utc.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Fact]
    public void From_LocalTime_IsTheSameMomentInUtc()
    {
        DateTime utc = UtcTime.From(DateTime.SpecifyKind(Noon, DateTimeKind.Utc).ToLocalTime())!.Value;

        utc.Should().Be(Noon);
        utc.Kind.Should().Be(DateTimeKind.Utc);
    }
}
