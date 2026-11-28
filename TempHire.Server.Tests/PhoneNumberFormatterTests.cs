using TempHire.Server.PhoneNumbers;
using Xunit;

namespace TempHire.Server.Tests;

/// <summary>
/// The preferred way to write a phone number, <c>(206) 555-1234</c>, from any of the formats the
/// <c>PHONE_NUMBER_FORMAT</c> rule accepts: the C# twin of the clients' <c>formatPhoneNumber</c>,
/// with the same cases as their <c>phone-number.spec.ts</c>.
/// </summary>
public sealed class PhoneNumberFormatterTests
{
    [Theory]
    [InlineData("2065551234")]
    [InlineData("206-555-1234")]
    [InlineData("206.555.1234")]
    [InlineData("206 555 1234")]
    [InlineData("(206) 555-1234")]
    [InlineData("(206)555-1234")]
    [InlineData("12065551234")]
    [InlineData("+12065551234")]
    [InlineData("1-206-555-1234")]
    [InlineData("+1 (206) 555-1234")]
    public void Every_accepted_format_is_written_as_206_555_1234(string number) =>
        Assert.Equal("(206) 555-1234", PhoneNumberFormatter.Format(number));

    [Theory]
    [InlineData("555-1234")]
    [InlineData("206-555-12345")]
    [InlineData("22065551234")]
    [InlineData("")]
    [InlineData(null)]
    public void Anything_that_is_not_ten_digits_with_or_without_a_1_in_front_is_not_formatted(string number) =>
        Assert.Null(PhoneNumberFormatter.Format(number));

    /// <summary>Only ASCII digits count, as for the clients' <c>\D</c>: not, say, Arabic-Indic ones.</summary>
    [Fact]
    public void Only_ascii_digits_count() =>
        Assert.Null(PhoneNumberFormatter.Format("٢٠٦٥٥٥١٢٣٤"));
}
