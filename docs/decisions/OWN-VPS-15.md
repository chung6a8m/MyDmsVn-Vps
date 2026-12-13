# OWN-VPS-15 — Simplify LaptopNative TLS and certificate lifecycle

**Status** Approved on 2026-12-13.

The Owner extended the [OWN-VPS-14](OWN-VPS-14.md) SQL TLS exception to durable Development in the Windows [LaptopNative A workflow](OWN-VPS-13.md). The laptop can qualify Development against its existing SQL Server 2017 Developer instance while retaining HTTPS certificate validation.

- `Verified` remains the default. `EncryptedLoopback` is an explicit choice for owned LaptopNative Development and Integration databases. Every SQL connection uses `Encrypt=True;TrustServerCertificate=True` and a literal TCP loopback IP and port. Verify observed transport, SQL instance, database identity and ownership, schema, journal, backup, permissions and audit under the existing guards. The exact migrator must advertise support for the selected purpose. CI, B and production retain Verified SQL TLS.
- Reuse a trusted localhost PFX and protected password file outside the repository. Start and preflight validate the PFX's private key, validity period, server-authentication use, name and trust. The Owner supplies or renews the PFX when prerequisite checks refuse it. The laptop workflow does not provision certificates, alter Windows Trust Store or request per-run trust confirmation.
- Qualify Development Start/Stop and an explicit Verify with two exact source publications. Retain the database identity, epoch, signing and recovery state and selected data. The Avalonia backend contract pin stays fixed. DEV-21 live remains NOT_RUN without a compatible exact pin. B remains NOT_REQUESTED.

[PR #80](https://github.com/chung6a8m/MyDmsVn-Vps/pull/80) records executed checks. The [roadmap](../roadmap/README.md#vps-dev-01--native-laptop-development) tracks live disposition.
