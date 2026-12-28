// Copyright © Erickson Lopez. MIT License.

namespace EricksonLopez.Idempotency.MySql;

/// <summary>
/// Provides raw SQL script definitions for MySQL schema generation and indexes.
/// </summary>
public static class MySqlScripts
{
    /// <summary>
    /// Gets the DDL script for creating the idempotency records table and associated indexes in MySQL.
    /// </summary>
    public const string CreateTableScript = """
        CREATE TABLE IF NOT EXISTS idempotency_records (
            id CHAR(36) NOT NULL,
            tenant_id CHAR(36) NOT NULL,
            scope VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
            idempotency_key VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL,
            fingerprint VARCHAR(64) NOT NULL,
            status TINYINT NOT NULL, -- 1: Processing, 2: Completed, 3: Failed
            owner_token CHAR(36) NOT NULL,
            concurrency_version INT NOT NULL DEFAULT 1,
            response_status_code INT NULL,
            response_headers LONGTEXT NULL,
            response_body LONGBLOB NULL,
            created_at_utc DATETIME(6) NOT NULL,
            lease_expires_at_utc DATETIME(6) NOT NULL,
            completed_at_utc DATETIME(6) NULL,
            retention_expires_at_utc DATETIME(6) NOT NULL,
            PRIMARY KEY (tenant_id, scope, idempotency_key),
            INDEX ix_idempotency_records_retention (retention_expires_at_utc, status),
            INDEX ix_idempotency_records_stale_processing (lease_expires_at_utc, status)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_bin;
        """;
}
