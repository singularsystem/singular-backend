using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SingularSystem.Migrations
{
    /// <inheritdoc />
    public partial class SeedModule3TestData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Senha padrão para todos os usuários de teste: Teste@123
            // Hash gerado por PasswordHasher<ApplicationUser> do ASP.NET Core Identity
            const string passwordHash = "AQAAAAIAAYagAAAAEKAMnSQUr6an9voOrBCoRSuOUzzArPCGClHHmMSQs3Y0jVBljVi2fAcylKd7XB0upQ==";

            migrationBuilder.Sql($@"
-- 1. Garantir que as Roles necessárias para o Módulo 3 existem
IF NOT EXISTS (SELECT 1 FROM Roles WHERE NormalizedName = 'AUTONOMOUSPROFESSIONAL')
    INSERT INTO Roles (Id, Name, NormalizedName, ConcurrencyStamp) VALUES (NEWID(), 'AutonomousProfessional', 'AUTONOMOUSPROFESSIONAL', NEWID());

IF NOT EXISTS (SELECT 1 FROM Roles WHERE NormalizedName = 'SCHOOLADMIN')
    INSERT INTO Roles (Id, Name, NormalizedName, ConcurrencyStamp) VALUES (NEWID(), 'SchoolAdmin', 'SCHOOLADMIN', NEWID());

IF NOT EXISTS (SELECT 1 FROM Roles WHERE NormalizedName = 'TEACHER')
    INSERT INTO Roles (Id, Name, NormalizedName, ConcurrencyStamp) VALUES (NEWID(), 'Teacher', 'TEACHER', NEWID());

IF NOT EXISTS (SELECT 1 FROM Roles WHERE NormalizedName = 'PSYCHOLOGIST')
    INSERT INTO Roles (Id, Name, NormalizedName, ConcurrencyStamp) VALUES (NEWID(), 'Psychologist', 'PSYCHOLOGIST', NEWID());

IF NOT EXISTS (SELECT 1 FROM Roles WHERE NormalizedName = 'PSYCHOPEDAGOGUE')
    INSERT INTO Roles (Id, Name, NormalizedName, ConcurrencyStamp) VALUES (NEWID(), 'Psychopedagogue', 'PSYCHOPEDAGOGUE', NEWID());

IF NOT EXISTS (SELECT 1 FROM Roles WHERE NormalizedName = 'ADMIN')
    INSERT INTO Roles (Id, Name, NormalizedName, ConcurrencyStamp) VALUES (NEWID(), 'Admin', 'ADMIN', NEWID());

-- Variáveis para referenciar os IDs reais das Roles
DECLARE @TeacherRoleId NVARCHAR(450) = (SELECT TOP 1 Id FROM Roles WHERE NormalizedName = 'TEACHER');
DECLARE @AutonomousRoleId NVARCHAR(450) = (SELECT TOP 1 Id FROM Roles WHERE NormalizedName = 'AUTONOMOUSPROFESSIONAL');
DECLARE @SchoolAdminRoleId NVARCHAR(450) = (SELECT TOP 1 Id FROM Roles WHERE NormalizedName = 'SCHOOLADMIN');
DECLARE @PsychologistRoleId NVARCHAR(450) = (SELECT TOP 1 Id FROM Roles WHERE NormalizedName = 'PSYCHOLOGIST');
DECLARE @PsychopedagogueRoleId NVARCHAR(450) = (SELECT TOP 1 Id FROM Roles WHERE NormalizedName = 'PSYCHOPEDAGOGUE');

-- =========================================================================
-- CENÁRIO 1: User Standard Ativo (Cota 5 Alunos - 4 já cadastrados)
-- Email: standard@singularsystem.com.br | Senha: Teste@123
-- =========================================================================
IF NOT EXISTS (SELECT 1 FROM Users WHERE Id = '11111111-1111-1111-1111-111111111111')
BEGIN
    INSERT INTO Users (Id, FullName, State, City, DateOfBirth, Sex, Address, CreatedAt, IsActive, MustChangePassword, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, TenantId)
    VALUES ('11111111-1111-1111-1111-111111111111', 'Prof. Lucas Standard (Ativo)', 'SP', 'São Paulo', '1985-05-12', 2, 'Rua das Flores, 100', GETUTCDATE(), 1, 0, 'standard@singularsystem.com.br', 'STANDARD@SINGULARSYSTEM.COM.BR', 'standard@singularsystem.com.br', 'STANDARD@SINGULARSYSTEM.COM.BR', 1, '{passwordHash}', NEWID(), NEWID(), 0, 0, 0, 0, NULL);

    INSERT INTO UserRoles (UserId, RoleId) VALUES ('11111111-1111-1111-1111-111111111111', @TeacherRoleId);
    INSERT INTO UserRoles (UserId, RoleId) VALUES ('11111111-1111-1111-1111-111111111111', @AutonomousRoleId);
END

IF NOT EXISTS (SELECT 1 FROM PlanSubscriptions WHERE ID = 'a1111111-1111-1111-1111-111111111111')
BEGIN
    INSERT INTO PlanSubscriptions (ID, TenantId, PlanType, Status, QuotaDocuments, MaxUsers, ExternalPaymentId, StartDate, CreatedAt)
    VALUES ('a1111111-1111-1111-1111-111111111111', '11111111-1111-1111-1111-111111111111', 1, 1, 5, 0, 'pay_std_active_001', GETUTCDATE(), GETUTCDATE());
END

-- 4 alunos pré-cadastrados (para restar exatamente 1 vaga antes da cota 5):
IF NOT EXISTS (SELECT 1 FROM Students WHERE ID = '11111111-aaaa-1111-1111-111111111111')
    INSERT INTO Students (ID, FullName, Sex, DateOfBirth, Address, State, City, Serie, NameOfPersonResponsible, MaritalStatusParents, SkinColor, CreatedAt, IsActive, TenantId, RegistrationType)
    VALUES ('11111111-aaaa-1111-1111-111111111111', 'Enzo Gabriel da Silva', 2, '2016-03-10', 'Rua Alfa, 10', 'SP', 'São Paulo', 2, 'Maria Silva', 1, 1, GETUTCDATE(), 1, '11111111-1111-1111-1111-111111111111', 'Geral');

IF NOT EXISTS (SELECT 1 FROM Students WHERE ID = '11111111-aaaa-1111-1111-222222222222')
    INSERT INTO Students (ID, FullName, Sex, DateOfBirth, Address, State, City, Serie, NameOfPersonResponsible, MaritalStatusParents, SkinColor, CreatedAt, IsActive, TenantId, RegistrationType)
    VALUES ('11111111-aaaa-1111-1111-222222222222', 'Valentina Costa', 1, '2015-07-22', 'Rua Beta, 20', 'SP', 'São Paulo', 3, 'Carlos Costa', 1, 1, GETUTCDATE(), 1, '11111111-1111-1111-1111-111111111111', 'Geral');

IF NOT EXISTS (SELECT 1 FROM Students WHERE ID = '11111111-aaaa-1111-1111-333333333333')
    INSERT INTO Students (ID, FullName, Sex, DateOfBirth, Address, State, City, Serie, NameOfPersonResponsible, MaritalStatusParents, SkinColor, CreatedAt, IsActive, TenantId, RegistrationType)
    VALUES ('11111111-aaaa-1111-1111-333333333333', 'Bernardo Lima', 2, '2014-11-05', 'Rua Gama, 30', 'SP', 'São Paulo', 4, 'Ana Lima', 1, 1, GETUTCDATE(), 1, '11111111-1111-1111-1111-111111111111', 'Geral');

IF NOT EXISTS (SELECT 1 FROM Students WHERE ID = '11111111-aaaa-1111-1111-444444444444')
    INSERT INTO Students (ID, FullName, Sex, DateOfBirth, Address, State, City, Serie, NameOfPersonResponsible, MaritalStatusParents, SkinColor, CreatedAt, IsActive, TenantId, RegistrationType)
    VALUES ('11111111-aaaa-1111-1111-444444444444', 'Helena Souza', 1, '2016-01-18', 'Rua Delta, 40', 'SP', 'São Paulo', 2, 'Fernanda Souza', 1, 1, GETUTCDATE(), 1, '11111111-1111-1111-1111-111111111111', 'Geral');

-- =========================================================================
-- CENÁRIO 2: User Standard Inadimplente (Status PastDue)
-- Email: standard.pastdue@singularsystem.com.br | Senha: Teste@123
-- =========================================================================
IF NOT EXISTS (SELECT 1 FROM Users WHERE Id = '22222222-2222-2222-2222-222222222222')
BEGIN
    INSERT INTO Users (Id, FullName, State, City, DateOfBirth, Sex, Address, CreatedAt, IsActive, MustChangePassword, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, TenantId)
    VALUES ('22222222-2222-2222-2222-222222222222', 'Prof. Marcos Standard (Inadimplente - PastDue)', 'SP', 'São Paulo', '1982-08-14', 2, 'Av. Paulista, 1500', GETUTCDATE(), 1, 0, 'standard.pastdue@singularsystem.com.br', 'STANDARD.PASTDUE@SINGULARSYSTEM.COM.BR', 'standard.pastdue@singularsystem.com.br', 'STANDARD.PASTDUE@SINGULARSYSTEM.COM.BR', 1, '{passwordHash}', NEWID(), NEWID(), 0, 0, 0, 0, NULL);

    INSERT INTO UserRoles (UserId, RoleId) VALUES ('22222222-2222-2222-2222-222222222222', @TeacherRoleId);
    INSERT INTO UserRoles (UserId, RoleId) VALUES ('22222222-2222-2222-2222-222222222222', @AutonomousRoleId);
END

IF NOT EXISTS (SELECT 1 FROM PlanSubscriptions WHERE ID = 'a2222222-2222-2222-2222-222222222222')
BEGIN
    INSERT INTO PlanSubscriptions (ID, TenantId, PlanType, Status, QuotaDocuments, MaxUsers, ExternalPaymentId, StartDate, CreatedAt)
    VALUES ('a2222222-2222-2222-2222-222222222222', '22222222-2222-2222-2222-222222222222', 1, 2, 5, 0, 'pay_std_pastdue_002', DATEADD(day, -40, GETUTCDATE()), DATEADD(day, -40, GETUTCDATE()));
END

-- =========================================================================
-- CENÁRIO 3: User Standard Bloqueado (Status Suspended)
-- Email: standard.suspended@singularsystem.com.br | Senha: Teste@123
-- =========================================================================
IF NOT EXISTS (SELECT 1 FROM Users WHERE Id = '33333333-3333-3333-3333-333333333333')
BEGIN
    INSERT INTO Users (Id, FullName, State, City, DateOfBirth, Sex, Address, CreatedAt, IsActive, MustChangePassword, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, TenantId)
    VALUES ('33333333-3333-3333-3333-333333333333', 'Prof. Carlos Standard (Suspenso - Suspended)', 'SP', 'São Paulo', '1979-02-28', 2, 'Rua Ipiranga, 200', GETUTCDATE(), 1, 0, 'standard.suspended@singularsystem.com.br', 'STANDARD.SUSPENDED@SINGULARSYSTEM.COM.BR', 'standard.suspended@singularsystem.com.br', 'STANDARD.SUSPENDED@SINGULARSYSTEM.COM.BR', 1, '{passwordHash}', NEWID(), NEWID(), 0, 0, 0, 0, NULL);

    INSERT INTO UserRoles (UserId, RoleId) VALUES ('33333333-3333-3333-3333-333333333333', @TeacherRoleId);
    INSERT INTO UserRoles (UserId, RoleId) VALUES ('33333333-3333-3333-3333-333333333333', @AutonomousRoleId);
END

IF NOT EXISTS (SELECT 1 FROM PlanSubscriptions WHERE ID = 'a3333333-3333-3333-3333-333333333333')
BEGIN
    INSERT INTO PlanSubscriptions (ID, TenantId, PlanType, Status, QuotaDocuments, MaxUsers, ExternalPaymentId, StartDate, CreatedAt)
    VALUES ('a3333333-3333-3333-3333-333333333333', '33333333-3333-3333-3333-333333333333', 1, 3, 5, 0, 'pay_std_suspended_003', DATEADD(day, -60, GETUTCDATE()), DATEADD(day, -60, GETUTCDATE()));
END

-- =========================================================================
-- CENÁRIO 4: User Golden Ativo (Ilimitado)
-- Email: golden@singularsystem.com.br | Senha: Teste@123
-- =========================================================================
IF NOT EXISTS (SELECT 1 FROM Users WHERE Id = '44444444-4444-4444-4444-444444444444')
BEGIN
    INSERT INTO Users (Id, FullName, State, City, DateOfBirth, Sex, Address, CreatedAt, IsActive, MustChangePassword, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, TenantId)
    VALUES ('44444444-4444-4444-4444-444444444444', 'Profa. Juliana Golden (Ilimitado)', 'SP', 'Campinas', '1990-10-15', 1, 'Av. Brasil, 500', GETUTCDATE(), 1, 0, 'golden@singularsystem.com.br', 'GOLDEN@SINGULARSYSTEM.COM.BR', 'golden@singularsystem.com.br', 'GOLDEN@SINGULARSYSTEM.COM.BR', 1, '{passwordHash}', NEWID(), NEWID(), 0, 0, 0, 0, NULL);

    INSERT INTO UserRoles (UserId, RoleId) VALUES ('44444444-4444-4444-4444-444444444444', @TeacherRoleId);
    INSERT INTO UserRoles (UserId, RoleId) VALUES ('44444444-4444-4444-4444-444444444444', @AutonomousRoleId);
END

IF NOT EXISTS (SELECT 1 FROM PlanSubscriptions WHERE ID = 'a4444444-4444-4444-4444-444444444444')
BEGIN
    INSERT INTO PlanSubscriptions (ID, TenantId, PlanType, Status, QuotaDocuments, MaxUsers, ExternalPaymentId, StartDate, CreatedAt)
    VALUES ('a4444444-4444-4444-4444-444444444444', '44444444-4444-4444-4444-444444444444', 2, 1, 0, 0, 'pay_gld_active_004', GETUTCDATE(), GETUTCDATE());
END

-- =========================================================================
-- CENÁRIO 5: User Empresa - Administrador da Escola (SchoolAdmin, Cota 3 Usuários)
-- Email: empresa.admin@singularsystem.com.br | Senha: Teste@123
-- =========================================================================
IF NOT EXISTS (SELECT 1 FROM Users WHERE Id = '55555555-5555-5555-5555-555555555555')
BEGIN
    INSERT INTO Users (Id, FullName, State, City, DateOfBirth, Sex, Address, CreatedAt, IsActive, MustChangePassword, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, TenantId)
    VALUES ('55555555-5555-5555-5555-555555555555', 'Diretoria Colégio Vanguarda (SchoolAdmin)', 'SP', 'São Paulo', '1975-04-20', 3, 'Rua das Palmeiras, 1000', GETUTCDATE(), 1, 0, 'empresa.admin@singularsystem.com.br', 'EMPRESA.ADMIN@SINGULARSYSTEM.COM.BR', 'empresa.admin@singularsystem.com.br', 'EMPRESA.ADMIN@SINGULARSYSTEM.COM.BR', 1, '{passwordHash}', NEWID(), NEWID(), 0, 0, 0, 0, NULL);

    INSERT INTO UserRoles (UserId, RoleId) VALUES ('55555555-5555-5555-5555-555555555555', @SchoolAdminRoleId);
END

IF NOT EXISTS (SELECT 1 FROM PlanSubscriptions WHERE ID = 'a5555555-5555-5555-5555-555555555555')
BEGIN
    INSERT INTO PlanSubscriptions (ID, TenantId, PlanType, Status, QuotaDocuments, MaxUsers, ExternalPaymentId, StartDate, CreatedAt)
    VALUES ('a5555555-5555-5555-5555-555555555555', '55555555-5555-5555-5555-555555555555', 3, 1, 0, 3, 'pay_emp_active_005', GETUTCDATE(), GETUTCDATE());
END

IF NOT EXISTS (SELECT 1 FROM TenantProfessionalConfigs WHERE TenantId = '55555555-5555-5555-5555-555555555555')
BEGIN
    INSERT INTO TenantProfessionalConfigs (Id, TenantId, PsychologistEnabled, PsychopedagogueEnabled, SocialWorkEnabled, UpdatedAt, UpdatedBy)
    VALUES ('c5555555-5555-5555-5555-555555555555', '55555555-5555-5555-5555-555555555555', 1, 1, 0, GETUTCDATE(), '55555555-5555-5555-5555-555555555555');
END

-- 2 Subordinados pré-cadastrados (para restar exatamente 1 vaga antes da cota de 3):
-- Subordinado 1: Professor
IF NOT EXISTS (SELECT 1 FROM Users WHERE Id = '66666666-6666-6666-6666-666666666666')
BEGIN
    INSERT INTO Users (Id, FullName, State, City, DateOfBirth, Sex, Address, CreatedAt, IsActive, MustChangePassword, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, TenantId)
    VALUES ('66666666-6666-6666-6666-666666666666', 'Prof. Rodrigo (Colégio Vanguarda)', 'SP', 'São Paulo', '1988-06-11', 2, 'Rua das Palmeiras, 1000', GETUTCDATE(), 1, 0, 'empresa.professor@singularsystem.com.br', 'EMPRESA.PROFESSOR@SINGULARSYSTEM.COM.BR', 'empresa.professor@singularsystem.com.br', 'EMPRESA.PROFESSOR@SINGULARSYSTEM.COM.BR', 1, '{passwordHash}', NEWID(), NEWID(), 0, 0, 0, 0, '55555555-5555-5555-5555-555555555555');

    INSERT INTO UserRoles (UserId, RoleId) VALUES ('66666666-6666-6666-6666-666666666666', @TeacherRoleId);
END

-- Subordinado 2: Psicóloga
IF NOT EXISTS (SELECT 1 FROM Users WHERE Id = '77777777-7777-7777-7777-777777777777')
BEGIN
    INSERT INTO Users (Id, FullName, State, City, DateOfBirth, Sex, Address, CreatedAt, IsActive, MustChangePassword, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, TenantId)
    VALUES ('77777777-7777-7777-7777-777777777777', 'Dra. Patricia Psicóloga (Colégio Vanguarda)', 'SP', 'São Paulo', '1992-09-30', 1, 'Rua das Palmeiras, 1000', GETUTCDATE(), 1, 0, 'empresa.psicologo@singularsystem.com.br', 'EMPRESA.PSICOLOGO@SINGULARSYSTEM.COM.BR', 'empresa.psicologo@singularsystem.com.br', 'EMPRESA.PSICOLOGO@SINGULARSYSTEM.COM.BR', 1, '{passwordHash}', NEWID(), NEWID(), 0, 0, 0, 0, '55555555-5555-5555-5555-555555555555');

    INSERT INTO UserRoles (UserId, RoleId) VALUES ('77777777-7777-7777-7777-777777777777', @PsychologistRoleId);
END

-- 2 Alunos cadastrados na Escola:
IF NOT EXISTS (SELECT 1 FROM Students WHERE ID = '55555555-aaaa-1111-1111-111111111111')
    INSERT INTO Students (ID, FullName, Sex, DateOfBirth, Address, State, City, Serie, NameOfPersonResponsible, MaritalStatusParents, SkinColor, CreatedAt, IsActive, TenantId, RegistrationType)
    VALUES ('55555555-aaaa-1111-1111-111111111111', 'Lucas Gabriel Escola', 2, '2015-02-14', 'Rua Escolar, 10', 'SP', 'São Paulo', 3, 'Renata Gabriel', 1, 1, GETUTCDATE(), 1, '55555555-5555-5555-5555-555555555555', 'Geral');

IF NOT EXISTS (SELECT 1 FROM Students WHERE ID = '55555555-aaaa-1111-1111-222222222222')
    INSERT INTO Students (ID, FullName, Sex, DateOfBirth, Address, State, City, Serie, NameOfPersonResponsible, MaritalStatusParents, SkinColor, CreatedAt, IsActive, TenantId, RegistrationType)
    VALUES ('55555555-aaaa-1111-1111-222222222222', 'Beatriz Silva Escola', 1, '2016-08-19', 'Rua Escolar, 20', 'SP', 'São Paulo', 2, 'Marcio Silva', 1, 1, GETUTCDATE(), 1, '55555555-5555-5555-5555-555555555555', 'Geral');

-- =========================================================================
-- CENÁRIO 6: User Público / Legado (Isolamento Geográfico sem Assinatura)
-- Email: publico.professor@singularsystem.com.br | Senha: Teste@123
-- =========================================================================
IF NOT EXISTS (SELECT 1 FROM Users WHERE Id = '88888888-8888-8888-8888-888888888888')
BEGIN
    INSERT INTO Users (Id, FullName, State, City, DateOfBirth, Sex, Address, CreatedAt, IsActive, MustChangePassword, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, TenantId)
    VALUES ('88888888-8888-8888-8888-888888888888', 'Prof. Roberto (Rede Pública Municipal)', 'SP', 'Santos', '1983-12-01', 2, 'Rua do Porto, 300', GETUTCDATE(), 1, 0, 'publico.professor@singularsystem.com.br', 'PUBLICO.PROFESSOR@SINGULARSYSTEM.COM.BR', 'publico.professor@singularsystem.com.br', 'PUBLICO.PROFESSOR@SINGULARSYSTEM.COM.BR', 1, '{passwordHash}', NEWID(), NEWID(), 0, 0, 0, 0, NULL);

    INSERT INTO UserRoles (UserId, RoleId) VALUES ('88888888-8888-8888-8888-888888888888', @TeacherRoleId);
END

-- =========================================================================
-- CENÁRIO 7: User Standard-B (Mesma Cidade de Lucas, para Teste de Isolamento)
-- Email: standard.vizinho@singularsystem.com.br | Senha: Teste@123
-- =========================================================================
IF NOT EXISTS (SELECT 1 FROM Users WHERE Id = '99999999-9999-9999-9999-999999999999')
BEGIN
    INSERT INTO Users (Id, FullName, State, City, DateOfBirth, Sex, Address, CreatedAt, IsActive, MustChangePassword, UserName, NormalizedUserName, Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp, ConcurrencyStamp, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, TenantId)
    VALUES ('99999999-9999-9999-9999-999999999999', 'Profa. Amanda Standard (Vizinha SP)', 'SP', 'São Paulo', '1987-03-25', 1, 'Rua Augusta, 800', GETUTCDATE(), 1, 0, 'standard.vizinho@singularsystem.com.br', 'STANDARD.VIZINHO@SINGULARSYSTEM.COM.BR', 'standard.vizinho@singularsystem.com.br', 'STANDARD.VIZINHO@SINGULARSYSTEM.COM.BR', 1, '{passwordHash}', NEWID(), NEWID(), 0, 0, 0, 0, NULL);

    INSERT INTO UserRoles (UserId, RoleId) VALUES ('99999999-9999-9999-9999-999999999999', @TeacherRoleId);
    INSERT INTO UserRoles (UserId, RoleId) VALUES ('99999999-9999-9999-9999-999999999999', @AutonomousRoleId);
END

IF NOT EXISTS (SELECT 1 FROM PlanSubscriptions WHERE ID = 'a9999999-9999-9999-9999-999999999999')
BEGIN
    INSERT INTO PlanSubscriptions (ID, TenantId, PlanType, Status, QuotaDocuments, MaxUsers, ExternalPaymentId, StartDate, CreatedAt)
    VALUES ('a9999999-9999-9999-9999-999999999999', '99999999-9999-9999-9999-999999999999', 1, 1, 5, 0, 'pay_std_vizinho_007', GETUTCDATE(), GETUTCDATE());
END

-- 2 Alunos de Amanda (não devem ser visíveis para Lucas nem vice-versa):
IF NOT EXISTS (SELECT 1 FROM Students WHERE ID = '99999999-aaaa-1111-1111-111111111111')
    INSERT INTO Students (ID, FullName, Sex, DateOfBirth, Address, State, City, Serie, NameOfPersonResponsible, MaritalStatusParents, SkinColor, CreatedAt, IsActive, TenantId, RegistrationType)
    VALUES ('99999999-aaaa-1111-1111-111111111111', 'Arthur Miguel Vizinho', 2, '2016-04-12', 'Rua Augusta, 810', 'SP', 'São Paulo', 2, 'Sandra Miguel', 1, 1, GETUTCDATE(), 1, '99999999-9999-9999-9999-999999999999', 'Geral');

IF NOT EXISTS (SELECT 1 FROM Students WHERE ID = '99999999-aaaa-1111-1111-222222222222')
    INSERT INTO Students (ID, FullName, Sex, DateOfBirth, Address, State, City, Serie, NameOfPersonResponsible, MaritalStatusParents, SkinColor, CreatedAt, IsActive, TenantId, RegistrationType)
    VALUES ('99999999-aaaa-1111-1111-222222222222', 'Alice Ferreira Vizinha', 1, '2015-10-30', 'Rua Augusta, 820', 'SP', 'São Paulo', 3, 'Paulo Ferreira', 1, 1, GETUTCDATE(), 1, '99999999-9999-9999-9999-999999999999', 'Geral');
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
-- Remover dados criados no Seed do Módulo 3
DELETE FROM Students WHERE TenantId IN (
    '11111111-1111-1111-1111-111111111111',
    '55555555-5555-5555-5555-555555555555',
    '99999999-9999-9999-9999-999999999999'
);

DELETE FROM TenantProfessionalConfigs WHERE TenantId = '55555555-5555-5555-5555-555555555555';

DELETE FROM PlanSubscriptions WHERE ID IN (
    'a1111111-1111-1111-1111-111111111111',
    'a2222222-2222-2222-2222-222222222222',
    'a3333333-3333-3333-3333-333333333333',
    'a4444444-4444-4444-4444-444444444444',
    'a5555555-5555-5555-5555-555555555555',
    'a9999999-9999-9999-9999-999999999999'
);

DELETE FROM UserRoles WHERE UserId IN (
    '11111111-1111-1111-1111-111111111111',
    '22222222-2222-2222-2222-222222222222',
    '33333333-3333-3333-3333-333333333333',
    '44444444-4444-4444-4444-444444444444',
    '55555555-5555-5555-5555-555555555555',
    '66666666-6666-6666-6666-666666666666',
    '77777777-7777-7777-7777-777777777777',
    '88888888-8888-8888-8888-888888888888',
    '99999999-9999-9999-9999-999999999999'
);

DELETE FROM Users WHERE Id IN (
    '11111111-1111-1111-1111-111111111111',
    '22222222-2222-2222-2222-222222222222',
    '33333333-3333-3333-3333-333333333333',
    '44444444-4444-4444-4444-444444444444',
    '55555555-5555-5555-5555-555555555555',
    '66666666-6666-6666-6666-666666666666',
    '77777777-7777-7777-7777-777777777777',
    '88888888-8888-8888-8888-888888888888',
    '99999999-9999-9999-9999-999999999999'
);
");
        }
    }
}
