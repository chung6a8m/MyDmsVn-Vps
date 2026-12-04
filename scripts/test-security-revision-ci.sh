#!/usr/bin/env bash
set -euo pipefail
test "${CI:-}" = true && test "${GITHUB_ACTIONS:-}" = true && test "${VPS07B_CI_EPHEMERAL_SQL:-}" = approved-container-only || exit 1
sql() {
  docker exec -e SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" vps07b-ci-sql /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b -Q "$1"
}
control="CiR23c@$(openssl rand -hex 24)"
runtime="CiR23r@$(openssl rand -hex 24)"
echo "::add-mask::$control"
echo "::add-mask::$runtime"
sql "CREATE LOGIN resilience23_control WITH PASSWORD='$control'; CREATE LOGIN resilience23_runtime WITH PASSWORD='$runtime'; GRANT VIEW SERVER STATE TO resilience23_control; GRANT VIEW ANY DEFINITION TO resilience23_control; GRANT VIEW SERVER PERFORMANCE STATE TO resilience23_control;"
export VPS07B_OPERATOR_APPROVAL=approved-maintenance-and-verified-backup
for mode in Fresh Behavior; do
  db="MyDmsVnVps07bCiResilience23$mode"
  sql "CREATE DATABASE [$db] COLLATE SQL_Latin1_General_CP1_CI_AS;"
  sql "USE [$db]; CREATE USER resilience23_control FOR LOGIN resilience23_control; ALTER ROLE db_owner ADD MEMBER resilience23_control;"
  admin="Server=localhost,1433;Initial Catalog=$db;User ID=resilience23_control;Password=$control;Encrypt=True;TrustServerCertificate=False;Pooling=False"
  export VPS07B_SQL_CONNECTION_STRING="$admin"
  if test "$mode" = Behavior; then
    dotnet "$VPS07B_CLI_DLL" migrate schema22
    sql "ALTER DATABASE [$db] SET RESTRICTED_USER;"
    if VPS07B_CI_FAULT=23:1 dotnet "$VPS07B_CLI_DLL" migrate schema23 >resilience23-fault.txt 2>&1; then exit 1; fi
    grep -Fq 'sql=51750;' resilience23-fault.txt
    dotnet "$VPS07B_CLI_DLL" migrate schema22
    sql "USE [$db]; IF OBJECT_ID('dbo.RecordSecurityRevisionConflict') IS NOT NULL THROW 51901,'Rollback leaked procedure.',1;"
  else
    sql "ALTER DATABASE [$db] SET RESTRICTED_USER;"
  fi
  dotnet "$VPS07B_CLI_DLL" migrate schema23 | tee "resilience23-$mode.txt"
  dotnet "$VPS07B_CLI_DLL" migrate schema23 | tee "resilience23-$mode-reentry.txt"
  grep -Fq 'target=schema23; source=schema23; 2 journals reconciled.' "resilience23-$mode-reentry.txt"
  if test "$mode" = Fresh; then
    sql "USE [$db]; EXEC(N'ALTER PROCEDURE dbo.RecordSecurityRevisionConflict AS SELECT 1');"
    if dotnet "$VPS07B_CLI_DLL" migrate schema23 >resilience23-drift.txt 2>&1; then exit 1; fi
    grep -Fq 'Migration.SecurityConflictFingerprintRefused:' resilience23-drift.txt
  else
    sql "ALTER DATABASE [$db] SET MULTI_USER;"
    sql "USE [$db]; CREATE USER resilience23_runtime FOR LOGIN resilience23_runtime; CREATE USER resilience23_migration WITHOUT LOGIN;"
    for grants in Provision-MyDmsVnWebPrincipals.sql Provision-MyDmsVnDesktopApiGrants.sql Provision-MyDmsVnWebPrincipals.sql; do
      docker exec -i -e SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" vps07b-ci-sql /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b -d "$db" -v WebRuntimeUser=resilience23_runtime MigrationUser=resilience23_migration <"deployment/sql/$grants"
    done
    export MYDMSVN_RESILIENCE23_MAINTENANCE_SQL="$admin"
    export MYDMSVN_RESILIENCE23_RUNTIME_SQL="Server=localhost,1433;Initial Catalog=$db;User ID=resilience23_runtime;Password=$runtime;Encrypt=True;TrustServerCertificate=False;Pooling=False"
  fi
done
cd src/MyDmsVn.Server.AspNetCoreHost
dotnet test ../../tests/MyDmsVn.Server.AspNetCoreHost.Tests -p:Vps04Server=true -p:Vps06bMediator=true -p:MasterWriteSql=true -c Release --no-build --filter 'FullyQualifiedName~MasterWriteSecurityRevisionSqlTests' --logger 'trx;LogFileName=resilience23.trx' --results-directory "$GITHUB_WORKSPACE"
python3 - "$GITHUB_WORKSPACE/resilience23.trx" <<'PY'
import sys
import xml.etree.ElementTree as ET
counts = ET.parse(sys.argv[1]).find(".//{*}Counters").attrib
assert all(counts[k] == "1" for k in ("total", "executed", "passed")), counts
PY
