using System.ComponentModel.DataAnnotations;
using System.Linq;
using SingularSystem.Extensions;

namespace SingularSystem.Validation
{
    public static class BrazilianDocumentValidators
    {
        public static string OnlyDigits(string? value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return new string(value.Where(char.IsDigit).ToArray());
        }

        public static bool IsValidCpf(string? cpf)
        {
            var digits = OnlyDigits(cpf);
            if (digits.Length != 11) return false;
            if (digits.All(c => c == digits[0])) return false;

            var sum = 0;
            for (var i = 0; i < 9; i++)
                sum += (digits[i] - '0') * (10 - i);

            var remainder = (sum * 10) % 11;
            if (remainder >= 10) remainder = 0;
            if (remainder != digits[9] - '0') return false;

            sum = 0;
            for (var i = 0; i < 10; i++)
                sum += (digits[i] - '0') * (11 - i);

            remainder = (sum * 10) % 11;
            if (remainder >= 10) remainder = 0;
            return remainder == digits[10] - '0';
        }

        public static bool IsValidSusCard(string? susCard)
        {
            var digits = OnlyDigits(susCard);
            if (digits.Length != 15) return false;

            var first = digits[0];
            if (first is '1' or '2')
            {
                var pis = digits.Substring(0, 11);
                var sum = 0;
                for (var i = 0; i < 11; i++)
                    sum += (pis[i] - '0') * (15 - i);

                var remainder = sum % 11;
                var dv = 11 - remainder;
                if (dv == 11) dv = 0;

                string expected;
                if (dv == 10)
                {
                    sum += 2;
                    remainder = sum % 11;
                    dv = 11 - remainder;
                    expected = $"{pis}001{dv}";
                }
                else
                {
                    expected = $"{pis}000{dv}";
                }

                return digits == expected;
            }

            if (first is '7' or '8' or '9')
            {
                var sum = 0;
                for (var i = 0; i < 15; i++)
                    sum += (digits[i] - '0') * (15 - i);

                return sum % 11 == 0;
            }

            return false;
        }

        public static bool IsValidStudentBirthDate(DateTime date)
        {
            if (date == DateTime.MinValue || date.Year < 1900)
                return false;

            var todayBrazil = DateTime.UtcNow.ToBrazilianTime().Date;
            return date.Date <= todayBrazil && date.Date <= DateTime.UtcNow.Date;
        }
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
    public class OptionalValidCpfAttribute : ValidationAttribute
    {
        public OptionalValidCpfAttribute()
            : base("CPF inválido. Informe um CPF válido com 11 dígitos ou deixe o campo em branco.")
        {
        }

        protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
        {
            if (value == null) return ValidationResult.Success;
            var str = value.ToString();
            if (string.IsNullOrWhiteSpace(str)) return ValidationResult.Success;

            return BrazilianDocumentValidators.IsValidCpf(str)
                ? ValidationResult.Success
                : new ValidationResult(ErrorMessage);
        }
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
    public class OptionalValidSusCardAttribute : ValidationAttribute
    {
        public OptionalValidSusCardAttribute()
            : base("Número do Cartão SUS inválido. Informe um número válido com 15 dígitos ou deixe o campo em branco.")
        {
        }

        protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
        {
            if (value == null) return ValidationResult.Success;
            var str = value.ToString();
            if (string.IsNullOrWhiteSpace(str)) return ValidationResult.Success;

            return BrazilianDocumentValidators.IsValidSusCard(str)
                ? ValidationResult.Success
                : new ValidationResult(ErrorMessage);
        }
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
    public class ValidStudentBirthDateAttribute : ValidationAttribute
    {
        public ValidStudentBirthDateAttribute()
            : base("Data de nascimento inválida. A data não pode estar no futuro.")
        {
        }

        protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
        {
            if (value == null) return new ValidationResult("A data de nascimento é obrigatória.");
            if (value is not DateTime date) return new ValidationResult(ErrorMessage);

            return BrazilianDocumentValidators.IsValidStudentBirthDate(date)
                ? ValidationResult.Success
                : new ValidationResult(ErrorMessage);
        }
    }
}
