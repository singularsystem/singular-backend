using System.Text;
using System.Text.Json;
using QuestPDF.Infrastructure;
using SingularSystem.Interfaces;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using SingularSystem.Services;
using Xunit;
using static SingularSystem.Services.PEIPDFGenerator;

namespace SingularSystem.Tests.Services;

public class PeiEnsinoMedioAndBnccPdfTests
{
    static PeiEnsinoMedioAndBnccPdfTests()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    private sealed class FilePeiSuggestionLoader : IPEISuggestionLoader
    {
        private readonly string _contentRoot;
        private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

        public FilePeiSuggestionLoader(string contentRoot) => _contentRoot = contentRoot;

        public IReadOnlyDictionary<string, PEISuggestionQuestion> Load(Subject subject, Serie serie)
        {
            var path = PEISuggestionPathResolver.Resolve(_contentRoot, subject, serie);
            Assert.True(System.IO.File.Exists(path), $"Arquivo PEI não encontrado: {path}");
            var json = System.IO.File.ReadAllText(path);
            var file = JsonSerializer.Deserialize<PEISuggestionFile>(json, JsonOpts);
            Assert.NotNull(file);
            return file!.Questions.ToDictionary(x => x.Id, x => x, StringComparer.OrdinalIgnoreCase);
        }
    }

    private sealed class EmptyPortageSuggestionLoader : IPortageSuggestionLoader
    {
        public IReadOnlyDictionary<string, PortageQuestion> LoadBank(AgeRange ageRange)
            => new Dictionary<string, PortageQuestion>();

        public string? GetSuggestion(AgeRange ageRange, string key, PlanResponse response)
            => null;
    }

    private static string FindSingularSystemContentRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "SingularSystem");
            if (Directory.Exists(Path.Combine(candidate, "Resources", "PEI")))
                return candidate;

            if (Directory.Exists(Path.Combine(dir.FullName, "Resources", "PEI")))
                return dir.FullName;

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Diretório Resources/PEI não encontrado a partir de AppContext.BaseDirectory.");
    }

    [Theory]
    [InlineData(Subject.Portuguese)]
    [InlineData(Subject.Mathematics)]
    [InlineData(Subject.Science)]
    [InlineData(Subject.History)]
    [InlineData(Subject.Geography)]
    [InlineData(Subject.English)]
    public void Resolve_HighSchoolSeries_MapsToExistingJsonFiles(Subject subject)
    {
        var contentRoot = FindSingularSystemContentRoot();
        var series = new[]
        {
            Serie.FirstYearHighSchool,
            Serie.SecondYearHighSchool,
            Serie.ThirdYearHighSchool,
        };

        var loader = new FilePeiSuggestionLoader(contentRoot);

        foreach (var serie in series)
        {
            var path = PEISuggestionPathResolver.Resolve(contentRoot, subject, serie);
            Assert.True(System.IO.File.Exists(path), $"Arquivo ausente para {subject} / {serie}: {path}");

            var bank = loader.Load(subject, serie);
            Assert.NotEmpty(bank);
            Assert.All(bank.Keys, key =>
            {
                var bncc = PEISuggestionPathResolver.FormatBnccCode(key);
                Assert.NotNull(bncc);
                Assert.StartsWith("EM13", bncc);
            });
        }
    }

    [Theory]
    [InlineData("ef01lp02", "EF01LP02")]
    [InlineData("EM13LGG101", "EM13LGG101")]
    [InlineData("em13mat301", "EM13MAT301")]
    [InlineData("lp1_leitura_1", "EF01LP16")]
    [InlineData("lp1_oralidade_1", "EF15LP09")]
    [InlineData("EI-0-1-1", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void FormatBnccCode_NormalizesValidAndLegacyKeys(string? input, string? expected)
    {
        Assert.Equal(expected, PEISuggestionPathResolver.FormatBnccCode(input));
    }

    [Fact]
    public async Task GenerateAsync_HighSchoolPei_ProducesValidPdfBytes()
    {
        var contentRoot = FindSingularSystemContentRoot();
        var loader = new FilePeiSuggestionLoader(contentRoot);
        var generator = new PEIPDFGenerator(loader, new EmptyPortageSuggestionLoader());

        var bank = loader.Load(Subject.Portuguese, Serie.FirstYearHighSchool);
        var firstQuestionKey = bank.Keys.First();

        var pei = new PEI
        {
            ID = Guid.NewGuid(),
            SchoolYear = 2026,
            Serie = Serie.FirstYearHighSchool,
            Student = new Student
            {
                FullName = "Estudante Ensino Médio",
                DateOfBirth = new DateTime(2010, 4, 15),
                School = new School { Name = "Colégio Estadual Teste" }
            },
            User = new ApplicationUser
            {
                FullName = "Professora Teste"
            },
            Subjects = new List<PEI_Subject>
            {
                new()
                {
                    ID = Guid.NewGuid(),
                    Subject = Subject.Portuguese,
                    Responses = new List<PEI_Response>
                    {
                        new()
                        {
                            ID = Guid.NewGuid(),
                            Key = firstQuestionKey,
                            Response = PlanResponse.WithAssistence,
                            Category = "BNCC"
                        }
                    }
                }
            }
        };

        var bytes = await generator.GenerateAsync(pei);

        Assert.NotNull(bytes);
        Assert.True(bytes.Length > 1000);
        var header = Encoding.ASCII.GetString(bytes, 0, 4);
        Assert.Equal("%PDF", header);
    }
}
