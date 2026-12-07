-- Script de seed para homologação da Migration_Roles_Checkout (Task 1.9, Req 11.20, 12.4, 12.5, 13.4)
-- Cria 3 usuários legados:
--   1) legacy-clinic-admin: possui ClinicAdmin (deve migrar para SchoolAdmin e perder ClinicAdmin)
--   2) legacy-auto-std: possui apenas AutonomousProfessional com assinatura Standard (deve ganhar Teacher)
--   3) legacy-auto-nosub: possui apenas AutonomousProfessional sem assinatura (deve permanecer inalterado e ser logado por UserId/TenantId)

IF NOT EXISTS (SELECT 1 FROM Roles WHERE NormalizedName = 'CLINICADMIN')
    INSERT INTO Roles (Id, Name, NormalizedName, ConcurrencyStamp)
    VALUES (CONVERT(NVARCHAR(450), NEWID()), 'ClinicAdmin', 'CLINICADMIN', CONVERT(NVARCHAR(MAX), NEWID()));

IF NOT EXISTS (SELECT 1 FROM Roles WHERE NormalizedName = 'AUTONOMOUSPROFESSIONAL')
    INSERT INTO Roles (Id, Name, NormalizedName, ConcurrencyStamp)
    VALUES (CONVERT(NVARCHAR(450), NEWID()), 'AutonomousProfessional', 'AUTONOMOUSPROFESSIONAL', CONVERT(NVARCHAR(MAX), NEWID()));

DECLARE @ClinicRoleId NVARCHAR(450) = (SELECT TOP 1 Id FROM Roles WHERE NormalizedName = 'CLINICADMIN');
DECLARE @AutoRoleId NVARCHAR(450) = (SELECT TOP 1 Id FROM Roles WHERE NormalizedName = 'AUTONOMOUSPROFESSIONAL');
DECLARE @Hash NVARCHAR(MAX) = 'AQAAAAIAAYagAAAAEKAMnSQUr6an9voOrBCoRSuOUzzArPCGClHHmMSQs3Y0jVBljVi2fAcylKd7XB0upQ==';

-- 1) ClinicAdmin legado
IF NOT EXISTS (SELECT 1 FROM Users WHERE Id = 'd0000001-0000-4000-8000-000000000001')
BEGIN
    INSERT INTO Users (Id, FullName, State, City, DateOfBirth, Sex, Address, CreatedAt, IsActive, MustChangePassword, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, TenantId)
    VALUES ('d0000001-0000-4000-8000-000000000001', 'Gestor Legado ClinicAdmin', '', '', '1990-01-01', 0, '', GETUTCDATE(), 1, 0, 'legado.clinic@homolog.singularsystem.com.br', 'LEGADO.CLINIC@HOMOLOG.SINGULARSYSTEM.COM.BR', 'legado.clinic@homolog.singularsystem.com.br', 'LEGADO.CLINIC@HOMOLOG.SINGULARSYSTEM.COM.BR', 1, @Hash, NEWID(), NEWID(), 0, 0, 0, 0, 'd0000001-0000-4000-8000-000000000001');

    INSERT INTO UserRoles (UserId, RoleId) VALUES ('d0000001-0000-4000-8000-000000000001', @ClinicRoleId);
END

-- 2) AutonomousProfessional legado com assinatura Standard
IF NOT EXISTS (SELECT 1 FROM Users WHERE Id = 'd0000001-0000-4000-8000-000000000002')
BEGIN
    INSERT INTO Users (Id, FullName, State, City, DateOfBirth, Sex, Address, CreatedAt, IsActive, MustChangePassword, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, TenantId)
    VALUES ('d0000001-0000-4000-8000-000000000002', 'Profissional Legado Standard', '', '', '1990-01-01', 0, '', GETUTCDATE(), 1, 0, 'legado.standard@homolog.singularsystem.com.br', 'LEGADO.STANDARD@HOMOLOG.SINGULARSYSTEM.COM.BR', 'legado.standard@homolog.singularsystem.com.br', 'LEGADO.STANDARD@HOMOLOG.SINGULARSYSTEM.COM.BR', 1, @Hash, NEWID(), NEWID(), 0, 0, 0, 0, 'd0000001-0000-4000-8000-000000000002');

    INSERT INTO UserRoles (UserId, RoleId) VALUES ('d0000001-0000-4000-8000-000000000002', @AutoRoleId);

    INSERT INTO PlanSubscriptions (ID, TenantId, PlanType, Status, QuotaDocuments, MaxUsers, ExternalPaymentId, StartDate, CreatedAt)
    VALUES ('e0000001-0000-4000-8000-000000000002', 'd0000001-0000-4000-8000-000000000002', 1, 1, 5, 0, 'ord-legado-std', GETUTCDATE(), GETUTCDATE());
END

-- 3) AutonomousProfessional legado SEM assinatura localizável
IF NOT EXISTS (SELECT 1 FROM Users WHERE Id = 'd0000001-0000-4000-8000-000000000003')
BEGIN
    INSERT INTO Users (Id, FullName, State, City, DateOfBirth, Sex, Address, CreatedAt, IsActive, MustChangePassword, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, TenantId)
    VALUES ('d0000001-0000-4000-8000-000000000003', 'Profissional Legado Sem Assinatura', '', '', '1990-01-01', 0, '', GETUTCDATE(), 1, 0, 'legado.semassinatura@homolog.singularsystem.com.br', 'LEGADO.SEMASSINATURA@HOMOLOG.SINGULARSYSTEM.COM.BR', 'legado.semassinatura@homolog.singularsystem.com.br', 'LEGADO.SEMASSINATURA@HOMOLOG.SINGULARSYSTEM.COM.BR', 1, @Hash, NEWID(), NEWID(), 0, 0, 0, 0, 'd0000001-0000-4000-8000-000000000003');

    INSERT INTO UserRoles (UserId, RoleId) VALUES ('d0000001-0000-4000-8000-000000000003', @AutoRoleId);
END

-- Consulta de conferência após aplicar `dotnet ef database update` (executar 2x para confirmar idempotência):
-- SELECT u.Id, r.Name FROM Users u INNER JOIN UserRoles ur ON ur.UserId = u.Id INNER JOIN Roles r ON r.Id = ur.RoleId WHERE u.Id LIKE 'd0000001-%' ORDER BY u.Id, r.Name;
-- SELECT PlanType, ProductId, Role FROM CheckoutProductPlanMap ORDER BY PlanType;
