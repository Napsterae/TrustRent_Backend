namespace TrustRent.Shared.Validation;

/// <summary>
/// Portuguese NIF (numero de identificacao fiscal) validation.
/// 9 digits; the final digit is a mod-11 check digit over the first 8 digits
/// weighted 9..2 descending. Remainder 0 or 1 maps to check digit 0,
/// otherwise the check digit is 11 - remainder.
/// </summary>
public static class NifValidator
{
    public static bool IsValid(string? nif)
    {
        var normalized = Normalize(nif);
        if (normalized == null)
            return false;

        var sum = 0;
        for (var i = 0; i < 8; i++)
            sum += (normalized[i] - '0') * (9 - i);

        var remainder = sum % 11;
        var checkDigit = remainder < 2 ? 0 : 11 - remainder;
        return checkDigit == normalized[8] - '0';
    }

    /// <summary>Returns the NIF trimmed when it is exactly 9 digits, otherwise null.</summary>
    public static string? Normalize(string? nif)
    {
        if (string.IsNullOrWhiteSpace(nif))
            return null;

        var trimmed = nif.Trim();
        if (trimmed.Length != 9 || !trimmed.All(char.IsDigit))
            return null;

        return trimmed;
    }
}
