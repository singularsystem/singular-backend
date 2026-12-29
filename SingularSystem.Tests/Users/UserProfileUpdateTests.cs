using System.ComponentModel.DataAnnotations;
using SingularSystem.DTOs.Students;
using SingularSystem.DTOs.Users;
using SingularSystem.Mappers;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using Xunit;

namespace SingularSystem.Tests.Users;

public class UserProfileAndStudentDtoTests
{
    [Fact]
    public void UserResponse_SentinelDate1900_ReturnsEmptyFormattedDateAndZeroAge()
    {
        var resp = new UserResponse
        {
            ID = "u1",
            DateOfBirth = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        Assert.Equal(string.Empty, resp.FormattedDateOfBirth);
        Assert.Equal(0, resp.Age);
    }

    [Fact]
    public void UserUpdateRequest_AllowsEmptyCityAndUpdatesSexAndBirthDate()
    {
        var req = new UserUpdateRequest
        {
            ID = "u1",
            FullName = "Professora Maria",
            Email = "maria@escola.com",
            City = "",
            Sex = "Feminino",
            DateOfBirth = new DateTime(1988, 3, 15),
        };

        var results = new List<ValidationResult>();
        var isValid = Validator.TryValidateObject(req, new ValidationContext(req), results, true);
        Assert.True(isValid, string.Join("; ", results.Select(r => r.ErrorMessage)));

        var user = new ApplicationUser
        {
            Id = "u1",
            Sex = Sex.None,
            DateOfBirth = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        ApplicationUserMapper.UpdateEntity(user, req);
        Assert.Equal(Sex.Female, user.Sex);
        Assert.Equal(new DateTime(1988, 3, 15, 0, 0, 0, DateTimeKind.Utc), user.DateOfBirth);
    }

    [Fact]
    public void StudentUpdateRequest_AllowsMissingSchoolFields()
    {
        var req = new StudentUpdateRequest
        {
            ID = Guid.NewGuid(),
            FullName = "Aluno Teste",
            Sex = "Masculino",
            DateOfBirth = new DateTime(2016, 6, 1),
            Address = "Rua A, 123",
            Serie = "1º Ano",
            NameOfPersonResponsible = "Responsável Teste",
            MaritalStatusParents = "Casados",
            SkinColor = "Parda",
            SchoolName = null,
            SchoolCity = null,
            SchoolState = null,
            CPF = null,
            SUSCard = null,
            RG = null,
        };

        var results = new List<ValidationResult>();
        var isValid = Validator.TryValidateObject(req, new ValidationContext(req), results, true);
        Assert.True(isValid, string.Join("; ", results.Select(r => r.ErrorMessage)));

        var entity = new Student { ID = req.ID, SchoolID = Guid.NewGuid() };
        StudentMapper.UpdateEntity(entity, req, null);
        Assert.Null(entity.SchoolID);
        Assert.Null(entity.School);
        Assert.Equal("Aluno Teste", entity.FullName);
    }
}
