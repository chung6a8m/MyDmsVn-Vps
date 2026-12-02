#!/usr/bin/env bash
# Disposable verified-TLS SQL2022 only. Invoked after the original 13-case and
# 3,000-sample schema20 gates; never migrates/downgrades an existing database.
set -euo pipefail
[[ "$CI" == true && "$GITHUB_ACTIONS" == true && "$VPS07B_CI_EPHEMERAL_SQL" == approved-container-only ]]
cd "$GITHUB_WORKSPACE"
protocol=docs/evidence/cache02a1-focused-perf-protocol.json
mkdir -p cache02-focused
cp "$protocol" cache02-focused/protocol.json
mkdir -p cache02-focused/writer-attribution
cp docs/evidence/cache02a1-writer-attribution-protocol.json cache02-focused/writer-attribution/protocol.json
sha256sum docs/evidence/cache02a1-writer-attribution-protocol.json > cache02-focused/writer-attribution/protocol.sha256
export CACHE02_CHECKOUT_SHA="$(git rev-parse HEAD)"
export CACHE02_CHECKOUT_TREE="$(git rev-parse HEAD^{tree})"
export CACHE02_PROTOCOL_SHA="$(sha256sum "$protocol" | cut -d' ' -f1)"
python3 - <<'PY'
import json, os, pathlib
pathlib.Path("cache02-focused/provenance.json").write_text(json.dumps({
    "reviewHead": os.environ["CACHE02_REVIEW_HEAD"],
    "checkoutSha": os.environ["CACHE02_CHECKOUT_SHA"],
    "checkoutTree": os.environ["CACHE02_CHECKOUT_TREE"],
    "protocolSha256": os.environ["CACHE02_PROTOCOL_SHA"],
    "runId": os.environ["GITHUB_RUN_ID"],
    "runAttempt": os.environ["GITHUB_RUN_ATTEMPT"],
}, indent=2) + "\n")
PY

# Preserve the exact protocol and failure receipt if provisioning fails.
trap 'status=$?; printf "exit=%s\n" "$status" > cache02-focused/workflow-exit.txt' EXIT
sql() {
  docker exec -e SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" vps07b-ci-sql \
    /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b -Q "$1"
}
runtime_password="CiCache02Perf@9$(openssl rand -hex 24)"
migration_password="CiCache02Perf@9$(openssl rand -hex 24)"
echo "::add-mask::$runtime_password"
echo "::add-mask::$migration_password"
sql "CREATE LOGIN cache02_perf_runtime WITH PASSWORD='$runtime_password'; CREATE LOGIN cache02_perf_migration WITH PASSWORD='$migration_password';"
export VPS07B_OPERATOR_APPROVAL=approved-maintenance-and-verified-backup
for schema in 19 20; do
  db="MyDmsVnVps07bCiCatalogLookupPerf$schema"
  sql "IF DB_ID(N'$db') IS NOT NULL THROW 51920,'Focused fixture already exists',1;"
  sql "CREATE DATABASE [$db] COLLATE SQL_Latin1_General_CP1_CI_AS;"
  admin="${VPS07B_CI_SQL_ADMIN_CONNECTION_STRING/Initial Catalog=master/Initial Catalog=$db}"
  runtime="Server=localhost,1433;Initial Catalog=$db;User ID=cache02_perf_runtime;Password=$runtime_password;Encrypt=True;TrustServerCertificate=False;Connection Timeout=6;Pooling=False"
  export "MYDMSVN_CACHE02_PERF${schema}_SQL=$admin"
  export "MYDMSVN_CACHE02_PERF${schema}_RUNTIME_SQL=$runtime"
  export VPS07B_SQL_CONNECTION_STRING="$admin"
  dotnet "$VPS07B_CLI_DLL" migrate schema19 | tee "cache02-focused/schema-$schema-before.txt"
  sql "USE [$db]; CREATE USER cache02_perf_runtime FOR LOGIN cache02_perf_runtime; CREATE USER cache02_perf_migration FOR LOGIN cache02_perf_migration;"
  for grants in Provision-MyDmsVnWebPrincipals.sql Provision-MyDmsVnDesktopApiGrants.sql Provision-MyDmsVnWebPrincipals.sql; do
    docker exec -i -e SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" vps07b-ci-sql \
      /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b -d "$db" \
      -v WebRuntimeUser=cache02_perf_runtime MigrationUser=cache02_perf_migration < "deployment/sql/$grants"
  done
  # Identical logical fixture, stable insertion order and fixed creation audit.
  # The schema20 fixture is populated before its one-way upgrade.
  sql "USE [$db]; DECLARE @i int=1; WHILE @i<=250 BEGIN INSERT dbo.Products(Code,Name,Unit,CreatedAtUtc) VALUES(CONCAT(N'CACHE02-B',RIGHT(CONCAT('000',@i),3)),CONCAT(N'Product ',@i),N'EA',CONVERT(datetime2,'2020-01-01T00:00:00')); SET @i+=1; END;"
  if [[ "$schema" == 20 ]]; then
    sql "ALTER DATABASE [$db] SET RESTRICTED_USER;"
    dotnet "$VPS07B_CLI_DLL" migrate schema20 | tee cache02-focused/schema-20-upgrade.txt
    grep -Fxq 'CACHE02_SCHEMA20_FULL_SHA256: C354F865C61A1DD1521AE94CD0DAC94D076BEF405904168ED70178ACB1FA1AC6' cache02-focused/schema-20-upgrade.txt
    sql "ALTER DATABASE [$db] SET MULTI_USER;"
    for grants in Provision-MyDmsVnWebPrincipals.sql Provision-MyDmsVnDesktopApiGrants.sql Provision-MyDmsVnWebPrincipals.sql; do
      docker exec -i -e SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" vps07b-ci-sql \
        /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b -d "$db" \
        -v WebRuntimeUser=cache02_perf_runtime MigrationUser=cache02_perf_migration < "deployment/sql/$grants"
    done
  fi
  sql "USE [$db]; UPDATE STATISTICS dbo.Products WITH FULLSCAN;"
done
run_test() {
  (
    cd src/MyDmsVn.Server.AspNetCoreHost
    dotnet test ../../tests/MyDmsVn.Server.AspNetCoreHost.Tests/MyDmsVn.Server.AspNetCoreHost.Tests.csproj \
      -p:Vps04Server=true -p:Vps06bMediator=true -p:MasterWriteSql=true -c Release --no-build \
      --filter "FullyQualifiedName~$1" --logger "trx;LogFileName=$2.trx" --results-directory "$GITHUB_WORKSPACE/cache02-focused"
  )
}
# The paired benchmark must execute first on the identical fixtures. Mixed
# contention then deliberately changes Product state only on schema20.
paired_status=0
run_test CatalogLookupCacheFocusedPerfSqlTests paired || paired_status=$?
# Attribution runs after the original paired workload and before mixed changes
# schema20 Product rows. Separate TRX, raw files, verdict; no acceptance waiver.
writer_status=1
if [[ "$paired_status" == 0 ]]; then
  writer_status=0
  run_test CatalogLookupCacheWriterAttributionSqlTests writer-attribution || writer_status=$?
fi
mixed_status=0
if [[ "$paired_status" == 0 ]]; then
  run_test CatalogLookupCacheMixedContentionSqlTests mixed || mixed_status=$?
else
  mixed_status=1
fi
evaluation_status=0
python3 scripts/evaluate-cache02a1-focused-perf.py --root cache02-focused --protocol "$protocol" || evaluation_status=$?
printf 'paired=%s\nmixed=%s\nevaluation=%s\n' "$paired_status" "$mixed_status" "$evaluation_status" > cache02-focused/gate-status.txt
attribution_status=0
python3 scripts/evaluate-cache02a1-writer-attribution.py --root cache02-focused --protocol docs/evidence/cache02a1-writer-attribution-protocol.json || attribution_status=$?
printf 'writer=%s\nattribution=%s\n' "$writer_status" "$attribution_status" > cache02-focused/writer-gate-status.txt
test "$paired_status" == 0 && test "$mixed_status" == 0 && test "$evaluation_status" == 0 && test "$writer_status" == 0 && test "$attribution_status" == 0
