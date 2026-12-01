using TrustRent.Shared.Validation;

namespace TrustRent.Tests.Shared;

public class NifValidatorTests
{
    [Theory]
    [InlineData("234567899")]   // personal NIF (2xxxxxxxx)
    [InlineData("501468617")]   // company NIF (5xxxxxxxx)
    [InlineData("100000010")]   // mod-11 remainder 0 maps to check digit 0
    [InlineData("100000100")]   // mod-11 remainder 1 maps to check digit 0
    public void IsValid_ValidNifs_ReturnsTrue(string nif)
    {
        Assert.True(NifValidator.IsValid(nif));
    }

    [Theory]
    [InlineData("234567891")]   // check digit should be 9
    [InlineData("234567890")]   // check digit should be 9
    [InlineData("501468611")]   // check digit should be 7
    public void IsValid_InvalidCheckDigit_ReturnsFalse(string nif)
    {
        Assert.False(NifValidator.IsValid(nif));
    }

    [Theory]
    [InlineData("23456789")]    // 8 digits
    [InlineData("2345678990")]  // 10 digits
    [InlineData("")]
    [InlineData("23456789a")]   // non-digit
    [InlineData("2345 67899")]  // inner space
    public void IsValid_WrongLengthOrFormat_ReturnsFalse(string nif)
    {
        Assert.False(NifValidator.IsValid(nif));
    }

    [Fact]
    public void IsValid_Null_ReturnsFalse()
    {
        Assert.False(NifValidator.IsValid(null));
    }

    [Fact]
    public void IsValid_SurroundingWhitespace_IsTrimmedAndValid()
    {
        Assert.True(NifValidator.IsValid(" 234567899 "));
    }

    [Fact]
    public void Normalize_ValidNif_ReturnsTrimmedDigits()
    {
        Assert.Equal("234567899", NifValidator.Normalize(" 234567899 "));
    }

    [Fact]
    public void Normalize_InvalidNif_ReturnsNull()
    {
        Assert.Null(NifValidator.Normalize("23456789"));
        Assert.Null(NifValidator.Normalize("abcdefghi"));
        Assert.Null(NifValidator.Normalize(""));
    }
}
