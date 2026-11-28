namespace TempHire.Server.PhoneNumbers;

/// <summary>
/// Writes a U.S. phone number the preferred way, <c>(206) 555-1234</c>, as the clients do when the
/// user leaves the phone number field (their <c>formatPhoneNumber</c>, in
/// <c>client/src/app/core/model/phone-number.ts</c>).  The C# twin of that function: the same
/// rule, tested with the same cases (<c>PhoneNumberFormatterTests</c>), so a number reads the same
/// whichever way it was saved.
///
/// <para>Used by the save interceptor (<c>TempHirePersistenceManager</c>), which writes every
/// phone number it saves this way, so a save that didn't go through the clients' formatting -
/// another client, a hand-made request - stores the preferred format all the same; and by Quinn's
/// phone number update (<c>Mcp/PhoneNumberUpdateTools</c>), which shows the user the number as it
/// will be saved.</para>
/// </summary>
public static class PhoneNumberFormatter
{
    /// <summary>
    /// The number as <c>(206) 555-1234</c>: its ten digits, after a country code 1 in front if there
    /// is one.  Null when the value doesn't have ten digits that way.
    ///
    /// <para>It only rearranges digits: whether the value was a phone number to begin with is the
    /// <c>PHONE_NUMBER_FORMAT</c> rule's to say (<c>206-555.1234</c> is not one, but has ten
    /// digits), so check that first.</para>
    /// </summary>
    public static string Format(string value)
    {
        var digits = new string((value ?? "").Where(char.IsAsciiDigit).ToArray());
        if (digits.Length == 11 && digits[0] == '1')
        {
            digits = digits[1..];
        }

        return digits.Length == 10 ? $"({digits[..3]}) {digits[3..6]}-{digits[6..]}" : null;
    }
}
