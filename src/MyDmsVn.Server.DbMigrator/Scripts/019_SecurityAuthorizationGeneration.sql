-- VPS-CACHE-01A. Forward-only candidate: production admission requires observed exact fingerprint.
CREATE TABLE dbo.SecurityAuthorizationGeneration
(
    Id tinyint NOT NULL CONSTRAINT PK_SecurityAuthorizationGeneration PRIMARY KEY,
    Generation bigint NOT NULL,
    CONSTRAINT CK_SecurityAuthorizationGeneration_Id CHECK (Id = 1),
    CONSTRAINT CK_SecurityAuthorizationGeneration_Nonnegative CHECK (Generation >= 0)
);
INSERT dbo.SecurityAuthorizationGeneration(Id, Generation) VALUES (1, 0);
GO
CREATE TRIGGER dbo.TR_Users_SecurityAuthorizationGeneration
ON dbo.Users
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    -- Same transaction and dbo ownership chain as the initiating DML.
    -- Refuse absent or exhausted marker; never silently wrap or skip.
    UPDATE dbo.SecurityAuthorizationGeneration
    SET Generation = Generation + 1
    WHERE Id = 1 AND Generation < 9223372036854775807;
    IF @@ROWCOUNT <> 1
        THROW 51819, 'Security authorization generation missing or exhausted.', 1;
END;
GO
CREATE TRIGGER dbo.TR_Roles_SecurityAuthorizationGeneration
ON dbo.Roles
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    -- Same transaction and dbo ownership chain as the initiating DML.
    -- Refuse absent or exhausted marker; never silently wrap or skip.
    UPDATE dbo.SecurityAuthorizationGeneration
    SET Generation = Generation + 1
    WHERE Id = 1 AND Generation < 9223372036854775807;
    IF @@ROWCOUNT <> 1
        THROW 51819, 'Security authorization generation missing or exhausted.', 1;
END;
GO
CREATE TRIGGER dbo.TR_UserRoles_SecurityAuthorizationGeneration
ON dbo.UserRoles
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    -- Same transaction and dbo ownership chain as the initiating DML.
    -- Refuse absent or exhausted marker; never silently wrap or skip.
    UPDATE dbo.SecurityAuthorizationGeneration
    SET Generation = Generation + 1
    WHERE Id = 1 AND Generation < 9223372036854775807;
    IF @@ROWCOUNT <> 1
        THROW 51819, 'Security authorization generation missing or exhausted.', 1;
END;
GO
CREATE TRIGGER dbo.TR_UserPermissions_SecurityAuthorizationGeneration
ON dbo.UserPermissions
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    -- Same transaction and dbo ownership chain as the initiating DML.
    -- Refuse absent or exhausted marker; never silently wrap or skip.
    UPDATE dbo.SecurityAuthorizationGeneration
    SET Generation = Generation + 1
    WHERE Id = 1 AND Generation < 9223372036854775807;
    IF @@ROWCOUNT <> 1
        THROW 51819, 'Security authorization generation missing or exhausted.', 1;
END;
GO
CREATE TRIGGER dbo.TR_RolePermissions_SecurityAuthorizationGeneration
ON dbo.RolePermissions
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    -- Same transaction and dbo ownership chain as the initiating DML.
    -- Refuse absent or exhausted marker; never silently wrap or skip.
    UPDATE dbo.SecurityAuthorizationGeneration
    SET Generation = Generation + 1
    WHERE Id = 1 AND Generation < 9223372036854775807;
    IF @@ROWCOUNT <> 1
        THROW 51819, 'Security authorization generation missing or exhausted.', 1;
END;
GO
CREATE TRIGGER dbo.TR_SystemSecuritySettings_SecurityAuthorizationGeneration
ON dbo.SystemSecuritySettings
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    -- Same transaction and dbo ownership chain as the initiating DML.
    -- Refuse absent or exhausted marker; never silently wrap or skip.
    UPDATE dbo.SecurityAuthorizationGeneration
    SET Generation = Generation + 1
    WHERE Id = 1 AND Generation < 9223372036854775807;
    IF @@ROWCOUNT <> 1
        THROW 51819, 'Security authorization generation missing or exhausted.', 1;
END;
GO
IF DATABASE_PRINCIPAL_ID(N'MyDmsVnWebRuntimeRole') IS NOT NULL
    GRANT SELECT ON OBJECT::dbo.SecurityAuthorizationGeneration TO MyDmsVnWebRuntimeRole;
