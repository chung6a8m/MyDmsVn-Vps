# OWN-VPS-14 — Encrypted loopback SQL for LaptopNative Integration

**Status** Approved on 2026-12-13.

[OWN-VPS-15](OWN-VPS-15.md) extends this policy prospectively to LaptopNative Development. The original Integration approval is recorded below.

The Owner selected “Cho phép SQL mã hóa nhưng bỏ kiểm chứng chứng chỉ, chỉ cho fixture Integration qua loopback.” This approves an opt-in exception to the SQL certificate validation rule in [OWN-VPS-13](OWN-VPS-13.md).

- Set `sqlTlsMode` to `EncryptedLoopback` only for a Windows LaptopNative Integration fixture with a unique owned `MyDmsVn_LaptopIT_<fixtureId>` database. Every SQL connection for that run uses an explicit TCP loopback IP and port, `Encrypt=True` and `TrustServerCertificate=True`. The provider verifies the observed loopback transport, SQL Server identity, Developer edition, database ownership and grants.
- Use the default `Verified` mode for Development and the ordinary native path. Existing Windows HTTPS trust, runtime privileges, CI migration/fault rules, B and customer deployment stay under their existing contracts.
- The exact pinned migrator must advertise the loopback capability before Create or Migrate can take effect. Its ordinary migration admission and journal checks still apply. Older product source that requires certificate validation continues to require that path.

The [roadmap](../roadmap/README.md#vps-dev-01--native-laptop-development) records actual qualification.
