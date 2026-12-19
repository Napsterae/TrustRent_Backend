# Private storage on a developer PC

Run from the backend repository in Windows PowerShell with Docker Desktop, .NET 8 and working NuGet restore. Use a fresh shell with no cloud or signing test overrides. The script refuses a Railway environment. The two MinIO instances are separate local servers on the same PC. They simulate recovery and do not provide disaster recovery.

## Start and create buckets

```powershell
.\local-storage\Start-Storage.ps1
$env:WK_STORAGE_TEST = 'local'
dotnet test TrustRent.Tests --filter FullyQualifiedName~PrivateStorageTests
```

The script sets process-local Storage variables and starts pinned [Chainguard MinIO](https://images.chainguard.dev/directory/image/minio/overview) containers with loopback ports 19000 and 19002. It keeps generated secrets under the current Windows user's LocalAppData in WeKaza/LocalStorage using PowerShell encrypted credential files. Preserve this directory while the Docker volumes are in use. Run the script again in any fresh shell. The first test creates four fixed wk- buckets if missing, exercises a round trip and removes the temporary test object. Without WK_STORAGE_TEST=local the MinIO integration body exits early. Use these servers for synthetic documents only.

## Include migrations and real storage I/O

Create a separate empty test database. Replace the example connection with the matching local connection in the test shell. Never use an existing application database or real user files.

```powershell
docker exec trustrent_postgres createdb -U trustrent_admin wk_storage_local
$env:WK_STORAGE_DB = 'Host=localhost;Port=5432;Database=wk_storage_local;Username=trustrent_admin;Password=<local password>'
dotnet test TrustRent.Tests --filter 'FullyQualifiedName~PrivateStorageTests|FullyQualifiedName~TemporaryDocumentTests'
```

The optional database test accepts localhost and a database name starting with wk_storage_. It applies the Leasing migrations and leaves synthetic evidence for recovery tests. Each run adds records. It uses a simulated signing provider, checks a generated contract, signed PDF reads, rejection of cross-lease access, corruption detection and recovery, then exercises the legacy migration with an encrypted audit. If using the normal API locally, start it from the shell containing the Storage variables with its normal development connection. WK_STORAGE_DB is only for the test suite. Keep the two databases separate.

## Restart and verify

```powershell
docker compose -f local-storage/compose.yaml restart primary recovery
.\local-storage\Start-Storage.ps1
dotnet run --project TrustRent.Api --no-launch-profile -- --storage-check
```

With the normal ConnectionStrings__PostgresConnection explicitly pointed at the disposable test database and the API's normal encryption settings supplied, run --storage-verify and --storage-inventory as described in the [Railway runbook](../Documentation/Storage/Railway.md). The check command only lists bucket prefixes and checks key configuration. Use the actual integration test to establish write and read capability.

Stop the two services with `docker compose -f local-storage/compose.yaml stop`. Keep the named volumes. Do not copy test keys, MinIO root credentials, placeholder encryption settings or Docker test endpoints to staging or production.

## Exercise the application room

After bucket creation and setup of a separate local test database as above, use the same test shell.

```powershell
.\local-storage\Start-Storage.ps1 -WithScanner
dotnet test TrustRent.Tests --filter 'FullyQualifiedName~ApplicationPdfTests|FullyQualifiedName~DocumentRoomTests|FullyQualifiedName~TemporaryDocumentTests'
docker compose -f local-storage/compose.yaml --profile documents stop
```

The optional profile waits for ClamAV on loopback port 13310. A first start needs internet access to obtain definitions. Keep the [clamd TCP service](https://docs.clamav.net/manual/Usage/ClamdProtocol.html) private. A missing or inconclusive result blocks publication. Without the local flags the workflow tests use simulated dependencies and the live scan test returns early. The HTTP tests use synthetic principals, an in-memory catalog and policy, a private test server, isolated Leasing database, local object storage and scanner. No actual signatures or payments are requested.
