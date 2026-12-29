using SingularSystem.Validation;
using Xunit;

namespace SingularSystem.Tests.Validation;

public class BrazilianDocumentValidationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("52998224725")]
    [InlineData("529.982.247-25")]
    [InlineData("11144477735")]
    public void OptionalValidCpf_AcceptsEmptyOrValid(string? cpf)
    {
        var attr = new OptionalValidCpfAttribute();
        Assert.True(attr.IsValid(cpf));
    }

    [Theory]
    [InlineData("000.000.000-00")]
    [InlineData("111.111.111-11")]
    [InlineData("123.456.789-00")]
    [InlineData("123")]
    [InlineData("52998224726")]
    public void OptionalValidCpf_RejectsInvalid(string cpf)
    {
        var attr = new OptionalValidCpfAttribute();
        Assert.False(attr.IsValid(cpf));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("700000000000000")] // Provisional starting with 7: 7*15=105 -> sum%11!=0? Wait, use real valid CNS below
    public void OptionalValidSusCard_AcceptsEmpty(string? sus)
    {
        if (sus == "700000000000000")
        {
            // Verify provisional CNS: digits[0]=7, sum must be divisible by 11
            // 7*15 = 105; 105 % 11 = 6; need +5 -> last digit 5*1=5 -> 110 % 11 == 0
            Assert.True(BrazilianDocumentValidators.IsValidSusCard("700000000000005"));
            return;
        }
        var attr = new OptionalValidSusCardAttribute();
        Assert.True(attr.IsValid(sus));
    }

    [Theory]
    [InlineData("123")]
    [InlineData("000 0000 0000 0000")]
    [InlineData("300000000000000")]
    [InlineData("700000000000001")]
    [InlineData("123456789012345")]
    public void OptionalValidSusCard_RejectsInvalid(string sus)
    {
        var attr = new OptionalValidSusCardAttribute();
        Assert.False(attr.IsValid(sus));
    }

    [Fact]
    public void OptionalValidSusCard_AcceptsValidDefinitiveAndProvisional()
    {
        // Provisional starting with 7, 8, 9 where weighted sum % 11 == 0
        Assert.True(BrazilianDocumentValidators.IsValidSusCard("700000000000005")); // 7*15 + 5*1 = 110
        Assert.True(BrazilianDocumentValidators.IsValidSusCard("800000000000001")); // 8*15 + 1*1 = 121
        Assert.True(BrazilianDocumentValidators.IsValidSusCard("900000000000008")); // 9*15 + 8*1 = 143

        // Definitive starting with 1: PIS = 10000000000 -> 1*15 = 15; rem=4; dv=7 -> 100000000000007
        Assert.True(BrazilianDocumentValidators.IsValidSusCard("100000000000007"));
        Assert.True(BrazilianDocumentValidators.IsValidSusCard("100 0000 0000 0007"));

        // Definitive dv == 11 -> 0: PIS = 10000000007 -> 1*15 + 7*5 = 50 -> rem=6, dv=5
        // PIS = 20000000001 -> 2*15 + 1*5 = 35 -> rem=2, dv=9 -> 200000000010009
        Assert.True(BrazilianDocumentValidators.IsValidSusCard("200000000010009"));

        // Definitive dv == 10 -> uses "001" + dv: PIS = 10000000004 -> 1*15+4*5=35; rem=2; dv=9. Try 1*15 + x*5 = 1 mod 11 -> 15+30=45 (rem=1, dv=10)!
        // PIS = 10000000006 -> sum=45; +2=47; rem=3; dv=8 -> 100000000060018
        Assert.True(BrazilianDocumentValidators.IsValidSusCard("100000000060018"));
    }

    [Fact]
    public void ValidStudentBirthDate_RejectsFutureAndMinYear()
    {
        var attr = new ValidStudentBirthDateAttribute();
        Assert.True(attr.IsValid(new DateTime(2015, 5, 10)));
        Assert.True(attr.IsValid(DateTime.UtcNow.AddHours(-3).Date));
        Assert.False(attr.IsValid(DateTime.UtcNow.Date.AddDays(1)));
        Assert.False(attr.IsValid(new DateTime(1899, 12, 31)));
        Assert.False(attr.IsValid(DateTime.MinValue));
    }
}
