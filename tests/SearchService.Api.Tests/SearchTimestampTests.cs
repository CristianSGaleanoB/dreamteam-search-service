using SearchService.Application.Indexing;

namespace SearchService.Api.Tests;

public class SearchTimestampTests
{
    [Theory]
    [InlineData("0001-01-01T00:00:00Z", -62135596800000000)]
    [InlineData("9999-12-31T23:59:59.999999Z", 253402300799999999)]
    [InlineData("1969-12-31T23:59:59.999999Z", -1)]
    [InlineData("1970-01-01T00:00:00.000001Z", 1)]
    [InlineData("2024-01-01T00:00:00.123001Z", 1704067200123001)]
    [InlineData("2024-01-01T00:00:00.123999Z", 1704067200123999)]
    [InlineData("2024-01-01T02:00:00.123001+02:00", 1704067200123001)]
    [InlineData("2024-01-01T00:00:00.123001-00:00", 1704067200123001)]
    public void ParsesExactUtcEpochMicroseconds(string timestamp, long expected)
    {
        Assert.True(SearchTimestamp.TryParseEpochMicroseconds(timestamp, out var actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0000-01-01T00:00:00Z")]
    [InlineData("2024-02-30T00:00:00Z")]
    [InlineData("2024-01-01T24:00:00Z")]
    [InlineData("2024-01-01T00:00:60Z")]
    [InlineData("2024-01-01T00:00:00.1234567Z")]
    [InlineData("2024-01-01T00:00:00")]
    [InlineData("2024-01-01T00:00:00+24:00")]
    [InlineData("2024-01-01T00:00:00+00:60")]
    [InlineData("0001-01-01T00:00:00+00:01")]
    [InlineData("9999-12-31T23:59:59.999999-00:01")]
    public void RejectsInvalidOrOutOfRangeTimestamps(string timestamp)
    {
        Assert.False(SearchTimestamp.TryParseEpochMicroseconds(timestamp, out var value));
        Assert.Equal(0, value);
    }
}
