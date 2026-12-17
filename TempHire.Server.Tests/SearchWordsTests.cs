using TempHire.Server.FreeTextSearch;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// How a keyword search reads a text (<see cref="SearchWords"/>): the words it looks for, without
/// common words and endings.  Shared by every keyword search; the staffing resources' is tested in
/// <see cref="StaffingResourceKeywordSearchTests"/>.
/// </summary>
public sealed class SearchWordsTests
{
    [Theory]
    [InlineData("Who on our staff can speak French?", new[] { "speak", "french" })]
    [InlineData("certified nurses", new[] { "certifi", "nurs" })]
    [InlineData("business class", new[] { "business", "class" })]
    [InlineData("C programming", new[] { "programm" })]
    [InlineData("x%y", new string[0])]
    [InlineData("who can", new string[0])]
    public void Leave_out_common_and_one_letter_words_and_endings(string text, string[] expected)
    {
        Assert.Equal(expected, SearchWords.Of(text));
    }

    [Fact]
    public void Are_at_most_eight()
    {
        Assert.Equal(SearchWords.MaxWords, SearchWords.Of("one two three four five six seven eight nine ten").Count);
    }
}
