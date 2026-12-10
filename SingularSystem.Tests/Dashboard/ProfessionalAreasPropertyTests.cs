using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FsCheck;
using FsCheck.Xunit;
using Microsoft.AspNetCore.Mvc;
using SingularSystem.Domain.Plans.Enums;
using SingularSystem.DTOs.Statistics;
using SingularSystem.Extensions;
using SingularSystem.Models;
using SingularSystem.Models.Entities;
using SingularSystem.Models.Enums;
using Xunit;

namespace SingularSystem.Tests.Dashboard
{
    public sealed class ProfessionalAreasPropertyTests
    {
        private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

        // Feature: modulo-3-3b-dashboard-por-plano, Property 16: Profissionais por área só com áreas ativas do tenant
        // Validates: Requirements 10.1, 10.2, 10.3, 10.4, 10.7, 10.8
        [Property(MaxTest = 100)]
        public Property Empresa_Professionals_Per_Area_Only_Includes_Active_Tenant_Areas(
            bool hasConfigRecord,
            bool psychEnabled,
            bool psychopedEnabled,
            bool socialEnabled,
            byte psychActiveCount,
            byte psychopedActiveCount,
            byte socialActiveCount,
            bool includeInactiveUsers,
            bool includeOtherTenantUsers,
            byte sexFilterChoice)
        {
            return VerifyAsync(
                hasConfigRecord,
                psychEnabled,
                psychopedEnabled,
                socialEnabled,
                psychActiveCount % 3,
                psychopedActiveCount % 3,
                socialActiveCount % 3,
                includeInactiveUsers,
                includeOtherTenantUsers,
                sexFilterChoice).GetAwaiter().GetResult().ToProperty();
        }

        private static async Task<bool> VerifyAsync(
            bool hasConfigRecord,
            bool psychEnabled,
            bool psychopedEnabled,
            bool socialEnabled,
            int psychActiveCount,
            int psychopedActiveCount,
            int socialActiveCount,
            bool includeInactiveUsers,
            bool includeOtherTenantUsers,
            byte sexFilterChoice)
        {
            var (db, userManager) = await DashboardTestHelpers.CreateInMemoryIdentityAsync($"p16-{Guid.NewGuid()}");

            var tenantA = "tenant-empresa-a";
            var tenantB = "tenant-empresa-b";

            var ownerA = new ApplicationUser { Id = tenantA, UserName = "ownerA@t.com", Email = "ownerA@t.com", FullName = "Diretoria A", IsActive = true };
            await userManager.CreateAsync(ownerA);
            await userManager.AddToRoleAsync(ownerA, "SchoolAdmin");

            if (hasConfigRecord)
            {
                db.TenantProfessionalConfigs.Add(new TenantProfessionalConfig
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantA,
                    PsychologistEnabled = psychEnabled,
                    PsychopedagogueEnabled = psychopedEnabled,
                    SocialWorkEnabled = socialEnabled,
                    UpdatedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }

            bool effPsych = !hasConfigRecord || psychEnabled;
            bool effPsychoped = !hasConfigRecord || psychopedEnabled;
            bool effSocial = hasConfigRecord && socialEnabled;

            var tenantUsers = new List<(string Role, Sex Sex, bool IsActive, string TenantId)>();

            async Task SeedRoleUsers(string role, int activeCount)
            {
                for (int i = 0; i < activeCount; i++)
                {
                    var sex = i % 2 == 0 ? Sex.Female : Sex.Male;
                    var u = new ApplicationUser
                    {
                        Id = $"{role}-act-{i}-{Guid.NewGuid():N}",
                        UserName = $"{role}{i}@a.com",
                        Email = $"{role}{i}@a.com",
                        FullName = $"{role} {i}",
                        Sex = sex,
                        IsActive = true,
                        TenantId = tenantA
                    };
                    await userManager.CreateAsync(u);
                    await userManager.AddToRoleAsync(u, role);
                    tenantUsers.Add((role, sex, true, tenantA));
                }

                if (includeInactiveUsers)
                {
                    var inactive = new ApplicationUser
                    {
                        Id = $"{role}-inact-{Guid.NewGuid():N}",
                        UserName = $"{role}inact@a.com",
                        Email = $"{role}inact@a.com",
                        FullName = $"{role} Inativo",
                        Sex = Sex.Female,
                        IsActive = false,
                        TenantId = tenantA
                    };
                    await userManager.CreateAsync(inactive);
                    await userManager.AddToRoleAsync(inactive, role);
                    tenantUsers.Add((role, Sex.Female, false, tenantA));
                }

                if (includeOtherTenantUsers)
                {
                    var other = new ApplicationUser
                    {
                        Id = $"{role}-other-{Guid.NewGuid():N}",
                        UserName = $"{role}other@b.com",
                        Email = $"{role}other@b.com",
                        FullName = $"{role} Outro",
                        Sex = Sex.Male,
                        IsActive = true,
                        TenantId = tenantB
                    };
                    await userManager.CreateAsync(other);
                    await userManager.AddToRoleAsync(other, role);
                    tenantUsers.Add((role, Sex.Male, true, tenantB));
                }
            }

            await SeedRoleUsers("Psychologist", psychActiveCount);
            await SeedRoleUsers("Psychopedagogue", psychopedActiveCount);
            await SeedRoleUsers("SocialWork", socialActiveCount);

            string? sexFilter = (sexFilterChoice % 3) switch
            {
                0 => "Feminino",
                1 => "Masculino",
                _ => null
            };

            var ctrl = DashboardTestHelpers.CreateStatisticsController(
                db,
                userManager,
                DashboardTestHelpers.MakePrivateTenant(tenantA, PlanType.Empresa),
                tenantA);

            var ok = Assert.IsType<OkObjectResult>(await ctrl.GetDashboardSummary(new DashboardFilter { Sex = sexFilter }));
            var dto = Assert.IsType<ApiResponse<DashboardSummaryResponse>>(ok.Value).Data!;
            var jsonObj = JsonNode.Parse(JsonSerializer.Serialize(dto, WebJsonOptions))!.AsObject();

            bool expectPsych = effPsych || psychActiveCount > 0;
            bool expectPsychoped = effPsychoped || psychopedActiveCount > 0;
            bool expectSocial = effSocial || socialActiveCount > 0;

            int ExpectedCount(string role) => tenantUsers.Count(u =>
                u.TenantId == tenantA &&
                u.IsActive &&
                u.Role == role &&
                (string.IsNullOrEmpty(sexFilter) || u.Sex.GetDisplayName() == sexFilter));

            var areas = dto.NumberOfProfessionalsPerArea!;
            if (areas.ContainsKey("Psicólogo(a)") != expectPsych) return false;
            if (areas.ContainsKey("Psicopedagogo(a)") != expectPsychoped) return false;
            if (areas.ContainsKey("Assistente Social") != expectSocial) return false;

            if (expectPsych && areas["Psicólogo(a)"] != ExpectedCount("Psychologist")) return false;
            if (expectPsychoped && areas["Psicopedagogo(a)"] != ExpectedCount("Psychopedagogue")) return false;
            if (expectSocial && areas["Assistente Social"] != ExpectedCount("SocialWork")) return false;

            if (jsonObj.ContainsKey("psychologistFinished") != expectPsych) return false;
            if (jsonObj.ContainsKey("psychologistInProgress") != expectPsych) return false;
            if (jsonObj.ContainsKey("psychologistSigned") != expectPsych) return false;

            if (jsonObj.ContainsKey("psychopedagogueFinished") != expectPsychoped) return false;
            if (jsonObj.ContainsKey("psychopedagogueInProgress") != expectPsychoped) return false;
            if (jsonObj.ContainsKey("psychopedagogueSigned") != expectPsychoped) return false;

            if (jsonObj.ContainsKey("socialWorkerFinished") != expectSocial) return false;
            if (jsonObj.ContainsKey("socialWorkerInProgress") != expectSocial) return false;
            if (jsonObj.ContainsKey("socialWorkerSigned") != expectSocial) return false;

            return true;
        }
    }
}
