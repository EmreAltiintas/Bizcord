# API Gateway

Ocelot gateway for the Bizcord User Service. Based on `apps/api-gateway` from
Bizcord-F2026/bizcord-microservices (originally written by Patrick Stolc), updated to .NET 10.

Changes in this copy:

- Routes for the User Service are in `src/Configuration/ocelot.user-service.json`. They point at the
  Docker Compose service name `user-service`.
- The JWT signing key is read from HashiCorp Vault at startup (`src/Vault`). It is no longer in
  `appsettings.Development.json`.
- The unprotected example route was removed.

Run it with the rest of the stack, see `docs/gateway.md`.
