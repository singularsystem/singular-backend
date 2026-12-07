using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SingularSystem.Migrations
{
    /// <inheritdoc />
    public partial class Migration_Roles_Checkout : Migration
    {
        public const string SqlServerUserRolesFixSql = @"
-- 1. Garantir que as roles SchoolAdmin e Teacher existam (idempotente)
IF NOT EXISTS (SELECT 1 FROM Roles WHERE NormalizedName = 'SCHOOLADMIN')
    INSERT INTO Roles (Id, Name, NormalizedName, ConcurrencyStamp)
    VALUES (CONVERT(NVARCHAR(450), NEWID()), 'SchoolAdmin', 'SCHOOLADMIN', CONVERT(NVARCHAR(MAX), NEWID()));

IF NOT EXISTS (SELECT 1 FROM Roles WHERE NormalizedName = 'TEACHER')
    INSERT INTO Roles (Id, Name, NormalizedName, ConcurrencyStamp)
    VALUES (CONVERT(NVARCHAR(450), NEWID()), 'Teacher', 'TEACHER', CONVERT(NVARCHAR(MAX), NEWID()));

-- 2. Atualizar eventuais linhas adicionais em CheckoutProductPlanMap (idempotente)
UPDATE CheckoutProductPlanMap
SET Role = 'SchoolAdmin'
WHERE PlanType = 3 AND Role = 'ClinicAdmin';

UPDATE CheckoutProductPlanMap
SET Role = 'AutonomousProfessional,Teacher'
WHERE PlanType IN (1, 2) AND Role = 'AutonomousProfessional';

DECLARE @SchoolAdminRoleId NVARCHAR(450) = (SELECT TOP 1 Id FROM Roles WHERE NormalizedName = 'SCHOOLADMIN');
DECLARE @ClinicAdminRoleId NVARCHAR(450) = (SELECT TOP 1 Id FROM Roles WHERE NormalizedName = 'CLINICADMIN');
DECLARE @TeacherRoleId NVARCHAR(450) = (SELECT TOP 1 Id FROM Roles WHERE NormalizedName = 'TEACHER');
DECLARE @AutonomousRoleId NVARCHAR(450) = (SELECT TOP 1 Id FROM Roles WHERE NormalizedName = 'AUTONOMOUSPROFESSIONAL');

-- 3. Migrar usuários legados ClinicAdmin -> SchoolAdmin (idempotente)
IF @ClinicAdminRoleId IS NOT NULL AND @SchoolAdminRoleId IS NOT NULL
BEGIN
    INSERT INTO UserRoles (UserId, RoleId)
    SELECT DISTINCT ur.UserId, @SchoolAdminRoleId
    FROM UserRoles ur
    WHERE ur.RoleId = @ClinicAdminRoleId
      AND NOT EXISTS (
          SELECT 1 FROM UserRoles existing
          WHERE existing.UserId = ur.UserId AND existing.RoleId = @SchoolAdminRoleId
      );

    DELETE FROM UserRoles
    WHERE RoleId = @ClinicAdminRoleId;
END

-- 4. Adicionar Teacher a usuários com AutonomousProfessional cuja assinatura mais recente é Standard (1) ou Golden (2) (idempotente)
IF @AutonomousRoleId IS NOT NULL AND @TeacherRoleId IS NOT NULL
BEGIN
    INSERT INTO UserRoles (UserId, RoleId)
    SELECT DISTINCT ur.UserId, @TeacherRoleId
    FROM UserRoles ur
    INNER JOIN Users u ON u.Id = ur.UserId
    CROSS APPLY (
        SELECT TOP 1 ps.PlanType
        FROM PlanSubscriptions ps
        WHERE ps.TenantId = COALESCE(NULLIF(u.TenantId, ''), u.Id)
        ORDER BY ps.CreatedAt DESC
    ) latestSub
    WHERE ur.RoleId = @AutonomousRoleId
      AND latestSub.PlanType IN (1, 2)
      AND NOT EXISTS (
          SELECT 1 FROM UserRoles existing
          WHERE existing.UserId = ur.UserId AND existing.RoleId = @TeacherRoleId
      );

    -- 5. Registrar usuários AutonomousProfessional sem assinatura localizável apenas por identificadores opacos (UserId/TenantId)
    INSERT INTO Logs (ID, CreatedAt, LogLevel, Message, Source, Details, UserID, EntityType, EntityID, Action)
    SELECT
        NEWID(),
        GETUTCDATE(),
        'Warning',
        LEFT('Migration_Roles_Checkout: usuario sem assinatura localizavel preservado. UserId=' + u.Id + ', TenantId=' + COALESCE(NULLIF(u.TenantId, ''), u.Id), 255),
        'Migration_Roles_Checkout',
        'UserId=' + u.Id + ';TenantId=' + COALESCE(NULLIF(u.TenantId, ''), u.Id),
        '00000000-0000-0000-0000-000000000000',
        'MigrationRolesCheckout',
        '00000000-0000-0000-0000-000000000000',
        'SkippedNoSubscription'
    FROM UserRoles ur
    INNER JOIN Users u ON u.Id = ur.UserId
    WHERE ur.RoleId = @AutonomousRoleId
      AND NOT EXISTS (
          SELECT 1 FROM PlanSubscriptions ps
          WHERE ps.TenantId = COALESCE(NULLIF(u.TenantId, ''), u.Id)
      )
      AND NOT EXISTS (
          SELECT 1 FROM Logs l
          WHERE l.Source = 'Migration_Roles_Checkout'
            AND l.Action = 'SkippedNoSubscription'
            AND l.Details = 'UserId=' + u.Id + ';TenantId=' + COALESCE(NULLIF(u.TenantId, ''), u.Id)
      );
END
";

        public const string SqliteUserRolesFixSql = @"
-- 1. Garantir que as roles SchoolAdmin e Teacher existam (idempotente)
INSERT INTO Roles (Id, Name, NormalizedName, ConcurrencyStamp)
SELECT lower(hex(randomblob(16))), 'SchoolAdmin', 'SCHOOLADMIN', lower(hex(randomblob(16)))
WHERE NOT EXISTS (SELECT 1 FROM Roles WHERE NormalizedName = 'SCHOOLADMIN');

INSERT INTO Roles (Id, Name, NormalizedName, ConcurrencyStamp)
SELECT lower(hex(randomblob(16))), 'Teacher', 'TEACHER', lower(hex(randomblob(16)))
WHERE NOT EXISTS (SELECT 1 FROM Roles WHERE NormalizedName = 'TEACHER');

-- 2. Atualizar eventuais linhas adicionais em CheckoutProductPlanMap (idempotente)
UPDATE CheckoutProductPlanMap
SET Role = 'SchoolAdmin'
WHERE PlanType = 3 AND Role = 'ClinicAdmin';

UPDATE CheckoutProductPlanMap
SET Role = 'AutonomousProfessional,Teacher'
WHERE PlanType IN (1, 2) AND Role = 'AutonomousProfessional';

-- 3. Migrar usuários legados ClinicAdmin -> SchoolAdmin (idempotente)
INSERT INTO UserRoles (UserId, RoleId)
SELECT DISTINCT ur.UserId, rSchool.Id
FROM UserRoles ur
INNER JOIN Roles rClinic ON rClinic.Id = ur.RoleId AND rClinic.NormalizedName = 'CLINICADMIN'
INNER JOIN Roles rSchool ON rSchool.NormalizedName = 'SCHOOLADMIN'
WHERE NOT EXISTS (
    SELECT 1 FROM UserRoles existing
    WHERE existing.UserId = ur.UserId AND existing.RoleId = rSchool.Id
);

DELETE FROM UserRoles
WHERE RoleId IN (SELECT Id FROM Roles WHERE NormalizedName = 'CLINICADMIN');

-- 4. Adicionar Teacher a usuários com AutonomousProfessional cuja assinatura mais recente é Standard (1) ou Golden (2)
INSERT INTO UserRoles (UserId, RoleId)
SELECT DISTINCT ur.UserId, rTeacher.Id
FROM UserRoles ur
INNER JOIN Roles rAuto ON rAuto.Id = ur.RoleId AND rAuto.NormalizedName = 'AUTONOMOUSPROFESSIONAL'
INNER JOIN Roles rTeacher ON rTeacher.NormalizedName = 'TEACHER'
INNER JOIN Users u ON u.Id = ur.UserId
WHERE (
    SELECT ps.PlanType
    FROM PlanSubscriptions ps
    WHERE ps.TenantId = COALESCE(NULLIF(u.TenantId, ''), u.Id)
    ORDER BY ps.CreatedAt DESC
    LIMIT 1
) IN (1, 2)
AND NOT EXISTS (
    SELECT 1 FROM UserRoles existing
    WHERE existing.UserId = ur.UserId AND existing.RoleId = rTeacher.Id
);

-- 5. Registrar usuários AutonomousProfessional sem assinatura localizável apenas por identificadores opacos (UserId/TenantId)
INSERT INTO Logs (ID, CreatedAt, LogLevel, Message, Source, Details, UserID, EntityType, EntityID, Action)
SELECT
    lower(hex(randomblob(4)) || '-' || hex(randomblob(2)) || '-4' || substr(hex(randomblob(2)),2) || '-a' || substr(hex(randomblob(2)),2) || '-' || hex(randomblob(6))),
    datetime('now'),
    'Warning',
    substr('Migration_Roles_Checkout: usuario sem assinatura localizavel preservado. UserId=' || u.Id || ', TenantId=' || COALESCE(NULLIF(u.TenantId, ''), u.Id), 1, 255),
    'Migration_Roles_Checkout',
    'UserId=' || u.Id || ';TenantId=' || COALESCE(NULLIF(u.TenantId, ''), u.Id),
    '00000000-0000-0000-0000-000000000000',
    'MigrationRolesCheckout',
    '00000000-0000-0000-0000-000000000000',
    'SkippedNoSubscription'
FROM UserRoles ur
INNER JOIN Roles rAuto ON rAuto.Id = ur.RoleId AND rAuto.NormalizedName = 'AUTONOMOUSPROFESSIONAL'
INNER JOIN Users u ON u.Id = ur.UserId
WHERE NOT EXISTS (
    SELECT 1 FROM PlanSubscriptions ps
    WHERE ps.TenantId = COALESCE(NULLIF(u.TenantId, ''), u.Id)
)
AND NOT EXISTS (
    SELECT 1 FROM Logs l
    WHERE l.Source = 'Migration_Roles_Checkout'
      AND l.Action = 'SkippedNoSubscription'
      AND l.Details = 'UserId=' || u.Id || ';TenantId=' || COALESCE(NULLIF(u.TenantId, ''), u.Id)
);
";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.UpdateData(
                table: "CheckoutProductPlanMap",
                keyColumn: "Id",
                keyValue: new Guid("c4000001-0000-4000-8000-000000000001"),
                column: "Role",
                value: "AutonomousProfessional,Teacher");

            migrationBuilder.UpdateData(
                table: "CheckoutProductPlanMap",
                keyColumn: "Id",
                keyValue: new Guid("c4000001-0000-4000-8000-000000000002"),
                column: "Role",
                value: "AutonomousProfessional,Teacher");

            migrationBuilder.UpdateData(
                table: "CheckoutProductPlanMap",
                keyColumn: "Id",
                keyValue: new Guid("c4000001-0000-4000-8000-000000000003"),
                column: "Role",
                value: "SchoolAdmin");

            var isSqlite = string.Equals(
                migrationBuilder.ActiveProvider,
                "Microsoft.EntityFrameworkCore.Sqlite",
                StringComparison.OrdinalIgnoreCase);

            migrationBuilder.Sql(isSqlite ? SqliteUserRolesFixSql : SqlServerUserRolesFixSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Req 12.6: Down restaura apenas a linha do mapeamento do plano Empresa para ClinicAdmin,
            // sem reverter roles de usuários já migrados nem remover roles criadas em Roles.
            migrationBuilder.UpdateData(
                table: "CheckoutProductPlanMap",
                keyColumn: "Id",
                keyValue: new Guid("c4000001-0000-4000-8000-000000000003"),
                column: "Role",
                value: "ClinicAdmin");
        }
    }
}
