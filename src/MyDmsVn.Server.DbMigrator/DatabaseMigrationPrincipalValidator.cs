using System;
using Microsoft.Data.SqlClient;

namespace MyDmsVn.Server.DbMigrator;

public sealed class DatabaseMigrationAuthorizationException : Exception
{
    public DatabaseMigrationAuthorizationException()
        : base("Tài khoản migration không có quyền CONTROL trên cơ sở dữ liệu đích. Không có thay đổi nào được thực hiện.")
    {
    }

    public string Code => "Migration.InsufficientPrivileges";
}

public static class DatabaseMigrationPrincipalValidator
{
    public static void Validate(SqlConnection connection)
    {
        if (connection == null)
        {
            throw new ArgumentNullException(nameof(connection));
        }

        if (connection.State != System.Data.ConnectionState.Open)
        {
            throw new ArgumentException("The SQL connection must be open.", nameof(connection));
        }

        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), N'DATABASE', N'CONTROL'), 0);";
        if (Convert.ToInt32(command.ExecuteScalar()) != 1)
        {
            throw new DatabaseMigrationAuthorizationException();
        }
    }
}
