-- =============================================================================
-- Singular System — Limpeza Segura das 9 Contas de Teste do Módulo 3 (VULN-03)
-- =============================================================================
-- Uso:
--   1. Execute primeiro com @ExecuteChanges = 0 (DRY-RUN / somente leitura).
--   2. Confira os registros retornados e confirme que nenhum registro clínico
--      real está vinculado a essas contas/tenants.
--   3. Somente após conferência, altere @ExecuteChanges para 1 e execute.
--
-- Alvos exatos (extraídos de Extensions/Seeders.cs - SeedModule3TestDataAsync):
--   - 9 Users (IDs 11111111-... até 99999999-... e respectivos e-mails de teste)
--   - 6 PlanSubscriptions (a1111111-..., a2222222-..., a3333333-...,
--                          a4444444-..., a5555555-..., a9999999-...)
--   - 1 TenantProfessionalConfigs (c5555555-...)
--   - 8 Students sintéticos (11111111-aaaa-..., 55555555-aaaa-..., 99999999-aaaa-...)
-- =============================================================================

SET NOCOUNT ON;
DECLARE @ExecuteChanges BIT = 0; -- 0 = DRY-RUN (somente leitura) | 1 = APLICAR ALTERAÇÕES

DECLARE @TestUserIds TABLE (Id NVARCHAR(450) PRIMARY KEY);
INSERT INTO @TestUserIds (Id) VALUES
    ('11111111-1111-1111-1111-111111111111'),
    ('22222222-2222-2222-2222-222222222222'),
    ('33333333-3333-3333-3333-333333333333'),
    ('44444444-4444-4444-4444-444444444444'),
    ('55555555-5555-5555-5555-555555555555'),
    ('66666666-6666-6666-6666-666666666666'),
    ('77777777-7777-7777-7777-777777777777'),
    ('88888888-8888-8888-8888-888888888888'),
    ('99999999-9999-9999-9999-999999999999');

DECLARE @TestEmails TABLE (NormalizedEmail NVARCHAR(256) PRIMARY KEY);
INSERT INTO @TestEmails (NormalizedEmail) VALUES
    ('STANDARD@SINGULARSYSTEM.COM.BR'),
    ('STANDARD.PASTDUE@SINGULARSYSTEM.COM.BR'),
    ('STANDARD.SUSPENDED@SINGULARSYSTEM.COM.BR'),
    ('GOLDEN@SINGULARSYSTEM.COM.BR'),
    ('EMPRESA.ADMIN@SINGULARSYSTEM.COM.BR'),
    ('EMPRESA.PROFESSOR@SINGULARSYSTEM.COM.BR'),
    ('EMPRESA.PSICOLOGO@SINGULARSYSTEM.COM.BR'),
    ('PUBLICO.PROFESSOR@SINGULARSYSTEM.COM.BR'),
    ('STANDARD.VIZINHO@SINGULARSYSTEM.COM.BR');

DECLARE @TestSubscriptionIds TABLE (ID UNIQUEIDENTIFIER PRIMARY KEY);
INSERT INTO @TestSubscriptionIds (ID) VALUES
    ('a1111111-1111-1111-1111-111111111111'),
    ('a2222222-2222-2222-2222-222222222222'),
    ('a3333333-3333-3333-3333-333333333333'),
    ('a4444444-4444-4444-4444-444444444444'),
    ('a5555555-5555-5555-5555-555555555555'),
    ('a9999999-9999-9999-9999-999999999999');

DECLARE @TestStudentIds TABLE (ID UNIQUEIDENTIFIER PRIMARY KEY);
INSERT INTO @TestStudentIds (ID) VALUES
    ('11111111-aaaa-1111-1111-111111111111'),
    ('11111111-aaaa-1111-1111-222222222222'),
    ('11111111-aaaa-1111-1111-333333333333'),
    ('11111111-aaaa-1111-1111-444444444444'),
    ('55555555-aaaa-1111-1111-111111111111'),
    ('55555555-aaaa-1111-1111-222222222222'),
    ('99999999-aaaa-1111-1111-111111111111'),
    ('99999999-aaaa-1111-1111-222222222222');

DECLARE @TestConfigId UNIQUEIDENTIFIER = 'c5555555-5555-5555-5555-555555555555';

-- =============================================================================
-- 1. PRÉ-VISUALIZAÇÃO (SEMPRE EXECUTADA)
-- =============================================================================
PRINT '=== PREVIEW: Users encontrados ===';
SELECT Id, Email, FullName, TenantId, IsActive, LockoutEnabled, LockoutEnd
FROM dbo.Users
WHERE Id IN (SELECT Id FROM @TestUserIds)
   OR NormalizedEmail IN (SELECT NormalizedEmail FROM @TestEmails);

PRINT '=== PREVIEW: PlanSubscriptions encontradas ===';
SELECT ID, TenantId, PlanType, Status, ExternalPaymentId, StartDate, EndDate
FROM dbo.PlanSubscriptions
WHERE ID IN (SELECT ID FROM @TestSubscriptionIds);

PRINT '=== PREVIEW: TenantProfessionalConfigs encontradas ===';
SELECT Id, TenantId
FROM dbo.TenantProfessionalConfigs
WHERE Id = @TestConfigId;

PRINT '=== PREVIEW: Students sintéticos encontrados ===';
SELECT ID, FullName, TenantId, IsActive
FROM dbo.Students
WHERE ID IN (SELECT ID FROM @TestStudentIds);

PRINT '=== PREVIEW: Contagem de registros clínicos vinculados aos alunos sintéticos ===';
SELECT
    (SELECT COUNT(*) FROM dbo.Reports WHERE StudentID IN (SELECT ID FROM @TestStudentIds)) AS ReportsCount,
    (SELECT COUNT(*) FROM dbo.PEIs    WHERE StudentID IN (SELECT ID FROM @TestStudentIds)) AS PEIsCount,
    (SELECT COUNT(*) FROM dbo.PAEEs   WHERE StudentID IN (SELECT ID FROM @TestStudentIds)) AS PAEEsCount;

-- =============================================================================
-- 2. DESATIVAÇÃO SEGURA (SOMENTE SE @ExecuteChanges = 1)
-- =============================================================================
IF @ExecuteChanges = 0
BEGIN
    PRINT '';
    PRINT 'MODO DRY-RUN (@ExecuteChanges = 0): nenhuma alteração foi aplicada.';
    PRINT 'Após validar os dados acima, altere @ExecuteChanges = 1 e execute novamente.';
    RETURN;
END

BEGIN TRY
    BEGIN TRANSACTION;

    -- 2.1 Desativa e invalida totalmente credenciais/JWTs das 9 contas de teste
    UPDATE dbo.Users
    SET IsActive = 0,
        SecurityStamp = CONVERT(NVARCHAR(MAX), NEWID()),
        LockoutEnabled = 1,
        LockoutEnd = '9999-12-31T23:59:59+00:00',
        PasswordHash = NULL
    WHERE Id IN (SELECT Id FROM @TestUserIds)
       OR NormalizedEmail IN (SELECT NormalizedEmail FROM @TestEmails);
    DECLARE @UsersAffected INT = @@ROWCOUNT;

    -- 2.2 Cancela as 6 assinaturas de teste (SubscriptionStatus.Cancelled = 4)
    UPDATE dbo.PlanSubscriptions
    SET Status = 4,
        EndDate = GETUTCDATE()
    WHERE ID IN (SELECT ID FROM @TestSubscriptionIds);
    DECLARE @SubsAffected INT = @@ROWCOUNT;

    -- 2.3 Desativa os 8 alunos sintéticos (soft-delete)
    UPDATE dbo.Students
    SET IsActive = 0
    WHERE ID IN (SELECT ID FROM @TestStudentIds);
    DECLARE @StudentsAffected INT = @@ROWCOUNT;

    COMMIT TRANSACTION;

    PRINT '';
    PRINT 'Limpeza concluída com sucesso!';
    PRINT 'Users desativados/bloqueados: ' + CAST(@UsersAffected AS NVARCHAR(10));
    PRINT 'PlanSubscriptions canceladas: ' + CAST(@SubsAffected AS NVARCHAR(10));
    PRINT 'Students sintéticos desativados: ' + CAST(@StudentsAffected AS NVARCHAR(10));
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0
        ROLLBACK TRANSACTION;

    DECLARE @ErrMsg NVARCHAR(4000) = ERROR_MESSAGE();
    PRINT 'ERRO — transação revertida: ' + @ErrMsg;
    THROW;
END CATCH;

-- =============================================================================
-- 3. EXCLUSÃO FÍSICA OPCIONAL (SOMENTE SE ReportsCount=0, PEIsCount=0, PAEEsCount=0)
--    Descomente e revise cuidadosamente apenas se quiser apagar os registros de vez.
-- =============================================================================
/*
BEGIN TRANSACTION;
    DELETE FROM dbo.Students WHERE ID IN (SELECT ID FROM @TestStudentIds);
    DELETE FROM dbo.TenantProfessionalConfigs WHERE Id = @TestConfigId;
    DELETE FROM dbo.PlanSubscriptions WHERE ID IN (SELECT ID FROM @TestSubscriptionIds);
    DELETE FROM dbo.UserRoles WHERE UserId IN (SELECT Id FROM @TestUserIds);
    DELETE FROM dbo.Users
    WHERE Id IN (SELECT Id FROM @TestUserIds)
       OR NormalizedEmail IN (SELECT NormalizedEmail FROM @TestEmails);
COMMIT TRANSACTION;
*/
