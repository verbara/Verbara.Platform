namespace Verbara.Platform.Storage.Postgres.Tests.Stores;

/// <summary>
/// <c>invoices</c>, <c>dunning_records</c> and <c>audit_entries</c> together, as every embedded migration leaves them
/// (tenant-delete-settles-billing). Its tests share the database and each uses fresh tenants.
/// </summary>
public sealed class BillingSettlementFixture() : MigratedPostgresFixture("postgres:16-alpine");

#pragma warning disable CA1711 // Identifiers should not have incorrect suffix - xunit convention
[CollectionDefinition("BillingSettlement")]
public class BillingSettlementCollection : ICollectionFixture<BillingSettlementFixture>;
#pragma warning restore CA1711
