using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Hadramout.Infrastructure;

/// <summary>Opens an owned local database with durable settings and atomic schema upgrades.</summary>
public static class DatabaseStore
{
    public const int CurrentSchemaVersion = 42;
    public const int ApplicationId = 0x484D4B54;

    public static SqliteConnection Open(string path) => OpenCore(path, SqliteOpenMode.ReadWriteCreate);

    internal static SqliteConnection OpenExisting(string path) => OpenCore(path, SqliteOpenMode.ReadWrite);

    private static SqliteConnection OpenCore(string path, SqliteOpenMode mode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("An absolute database path is required.", nameof(path));

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 10
        }.ToString());
        try
        {
            connection.Open();
            Execute(connection, null, "PRAGMA synchronous=FULL;");
            Execute(connection, null, "PRAGMA recursive_triggers=ON;");
            Upgrade(connection, allowInitialize: mode == SqliteOpenMode.ReadWriteCreate);

            // Journal mode is persistent; changing it is not permitted inside a transaction.
            using var journal = connection.CreateCommand();
            journal.CommandText = "PRAGMA journal_mode=WAL;";
            if (!string.Equals(journal.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The database does not support WAL.");
            Execute(connection, null, "PRAGMA synchronous=FULL;");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void Upgrade(SqliteConnection connection, bool allowInitialize)
    {
        // An immediate write transaction serializes schema initialization across processes.
        using var tx = connection.BeginTransaction(deferred: false);
        var version = ReadInt(connection, tx, "PRAGMA user_version;");
        var applicationId = ReadInt(connection, tx, "PRAGMA application_id;");

        if (version == 0)
        {
            if (!allowInitialize || applicationId != 0 || ReadInt(connection, tx,
                "SELECT count(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%';") != 0)
                throw new InvalidOperationException("An unrecognized unversioned database must not be overwritten.");

            Execute(connection, tx, SchemaV1);
            Execute(connection, tx, "PRAGMA application_id=0x484D4B54; PRAGMA user_version=1;");
            version = 1;
        }
        else if (applicationId != ApplicationId)
        {
            throw new InvalidOperationException("Database application identity does not match.");
        }

        if (version < 1 || version > CurrentSchemaVersion)
            throw new InvalidOperationException("Unsupported database schema version.");

        if (version == 1)
        {
            Execute(connection, tx, SchemaV2);
            Execute(connection, tx, "PRAGMA user_version=2;");
            version = 2;
        }

        if (version == 2)
        {
            Execute(connection, tx, SchemaV3);
            Execute(connection, tx, "PRAGMA user_version=3;");
            version = 3;
        }

        if (version == 3)
        {
            Execute(connection, tx, SchemaV4);
            Execute(connection, tx, "PRAGMA user_version=4;");
            version = 4;
        }

        if (version == 4)
        {
            Execute(connection, tx, SchemaV5);
            Execute(connection, tx, "PRAGMA user_version=5;");
            version = 5;
        }

        if (version == 5)
        {
            Execute(connection, tx, SchemaV6);
            Execute(connection, tx, "PRAGMA user_version=6;");
            version = 6;
        }

        if (version == 6)
        {
            Execute(connection, tx, SchemaV7);
            Execute(connection, tx, "PRAGMA user_version=7;");
            version = 7;
        }

        if (version == 7)
        {
            Execute(connection, tx, SchemaV8);
            Execute(connection, tx, "PRAGMA user_version=8;");
            version = 8;
        }

        if (version == 8)
        {
            Execute(connection, tx, SchemaV9);
            Execute(connection, tx, "PRAGMA user_version=9;");
            version = 9;
        }

        if (version == 9)
        {
            Execute(connection, tx, SchemaV10);
            Execute(connection, tx, "PRAGMA user_version=10;");
            version = 10;
        }

        if (version == 10)
        {
            Execute(connection, tx, SchemaV11);
            Execute(connection, tx, "PRAGMA user_version=11;");
            version = 11;
        }

        if (version == 11)
        {
            Execute(connection, tx, SchemaV12);
            Execute(connection, tx, "PRAGMA user_version=12;");
            version = 12;
        }

        if (version == 12)
        {
            Execute(connection, tx, SchemaV13);
            Execute(connection, tx, "PRAGMA user_version=13;");
            version = 13;
        }

        if (version == 13)
        {
            Execute(connection, tx, SchemaV14);
            Execute(connection, tx, "PRAGMA user_version=14;");
            version = 14;
        }

        if (version == 14)
        {
            Execute(connection, tx, SchemaV15);
            Execute(connection, tx, "PRAGMA user_version=15;");
            version = 15;
        }

        if (version == 15)
        {
            Execute(connection, tx, SchemaV16);
            Execute(connection, tx, "PRAGMA user_version=16;");
            version = 16;
        }

        if (version == 16)
        {
            Execute(connection, tx, SchemaV17);
            Execute(connection, tx, "PRAGMA user_version=17;");
            version = 17;
        }

        if (version == 17)
        {
            Execute(connection, tx, SchemaV18);
            Execute(connection, tx, "PRAGMA user_version=18;");
            version = 18;
        }

        if (version == 18)
        {
            Execute(connection, tx, SchemaV19);
            Execute(connection, tx, "PRAGMA user_version=19;");
            version = 19;
        }

        if (version == 19)
        {
            Execute(connection, tx, SchemaV20);
            Execute(connection, tx, "PRAGMA user_version=20;");
            version = 20;
        }

        if (version == 20)
        {
            Execute(connection, tx, SchemaV21);
            Execute(connection, tx, "PRAGMA user_version=21;");
            version = 21;
        }

        if (version == 21)
        {
            Execute(connection, tx, SchemaV22);
            Execute(connection, tx, "PRAGMA user_version=22;");
            version = 22;
        }

        if (version == 22)
        {
            Execute(connection, tx, SchemaV23);
            Execute(connection, tx, "PRAGMA user_version=23;");
            version = 23;
        }

        if (version == 23)
        {
            Execute(connection, tx, SchemaV24);
            Execute(connection, tx, "PRAGMA user_version=24;");
            version = 24;
        }

        if (version == 24)
        {
            Execute(connection, tx, SchemaV25);
            Execute(connection, tx, "PRAGMA user_version=25;");
            version = 25;
        }

        if (version == 25)
        {
            Execute(connection, tx, SchemaV26);
            Execute(connection, tx, "PRAGMA user_version=26;");
            version = 26;
        }

        if (version == 26)
        {
            Execute(connection, tx, SchemaV27);
            Execute(connection, tx, "PRAGMA user_version=27;");
            version = 27;
        }

        if (version == 27)
        {
            Execute(connection, tx, SchemaV28);
            Execute(connection, tx, "PRAGMA user_version=28;");
            version = 28;
        }

        if (version == 28)
        {
            Execute(connection, tx, SchemaV29);
            Execute(connection, tx, "PRAGMA user_version=29;");
            version = 29;
        }

        if (version == 29)
        {
            Execute(connection, tx, SchemaV30);
            Execute(connection, tx, "PRAGMA user_version=30;");
            version = 30;
        }

        if (version == 30)
        {
            Execute(connection, tx, SchemaV31);
            Execute(connection, tx, "PRAGMA user_version=31;");
            version = 31;
        }

        if (version == 31)
        {
            Execute(connection, tx, SchemaV32);
            Execute(connection, tx, "PRAGMA user_version=32;");
            version = 32;
        }

        if (version == 32)
        {
            Execute(connection, tx, SchemaV33);
            Execute(connection, tx, "PRAGMA user_version=33;");
            version = 33;
        }

        if (version == 33)
        {
            Execute(connection, tx, SchemaV34);
            Execute(connection, tx, "PRAGMA user_version=34;");
            version = 34;
        }

        if (version == 34)
        {
            Execute(connection, tx, SchemaV35);
            Execute(connection, tx, "PRAGMA user_version=35;");
            version = 35;
        }

        if (version == 35)
        {
            Execute(connection, tx, SchemaV36);
            Execute(connection, tx, "PRAGMA user_version=36;");
            version = 36;
        }

        if (version == 36)
        {
            Execute(connection, tx, SchemaV37);
            Execute(connection, tx, "PRAGMA user_version=37;");
            version = 37;
        }

        if (version == 37)
        {
            Execute(connection, tx, SchemaV38);
            Execute(connection, tx, "PRAGMA user_version=38;");
            version = 38;
        }

        if (version == 38)
        {
            Execute(connection, tx, SchemaV39);
            Execute(connection, tx, "PRAGMA user_version=39;");
            version = 39;
        }

        if (version == 39)
        {
            Execute(connection, tx, SchemaV40);
            Execute(connection, tx, "PRAGMA user_version=40;");
            version = 40;
        }

        if (version == 40)
        {
            Execute(connection, tx, SchemaV41);
            Execute(connection, tx, "PRAGMA user_version=41;");
            version = 41;
        }

        if (version == 41)
        {
            Execute(connection, tx, SchemaV42);
            Execute(connection, tx, "PRAGMA user_version=42;");
            version = 42;
        }

        if (version != CurrentSchemaVersion)
            throw new InvalidOperationException("Incomplete database migration.");
        tx.Commit();
    }

    private static int ReadInt(SqliteConnection connection, SqliteTransaction tx, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? tx, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // Frozen migration, not regenerated from the current EF model.
    private const string SchemaV1 = """
        CREATE TABLE sites (
            Id TEXT NOT NULL PRIMARY KEY,
            Name TEXT COLLATE BINARY NOT NULL,
            CONSTRAINT ck_site_name CHECK (length(trim(Name)) BETWEEN 1 AND 128)
        );
        CREATE UNIQUE INDEX IX_sites_Name ON sites(Name);
        CREATE TABLE routers (
            Id TEXT NOT NULL PRIMARY KEY,
            SiteId TEXT NOT NULL REFERENCES sites(Id) ON DELETE RESTRICT,
            Name TEXT COLLATE BINARY NOT NULL,
            CONSTRAINT ck_router_name CHECK (length(trim(Name)) BETWEEN 1 AND 128)
        );
        CREATE UNIQUE INDEX IX_routers_SiteId_Name ON routers(SiteId, Name);
        CREATE TABLE backends (
            Id TEXT NOT NULL PRIMARY KEY,
            RouterId TEXT NOT NULL REFERENCES routers(Id) ON DELETE RESTRICT,
            Kind INTEGER NOT NULL,
            CONSTRAINT ck_backend_kind CHECK (Kind IN (1,2,3,4))
        );
        CREATE UNIQUE INDEX IX_backends_RouterId_Kind ON backends(RouterId, Kind);
        CREATE TABLE plans (
            Id TEXT NOT NULL PRIMARY KEY,
            BackendId TEXT NOT NULL REFERENCES backends(Id) ON DELETE RESTRICT,
            Name TEXT COLLATE BINARY NOT NULL,
            UNIQUE (BackendId, Id),
            CONSTRAINT ck_plan_name CHECK (length(trim(Name)) BETWEEN 1 AND 128)
        );
        CREATE UNIQUE INDEX IX_plans_BackendId_Name ON plans(BackendId, Name);
        CREATE TABLE voucher_batches (
            Id TEXT NOT NULL PRIMARY KEY,
            BackendId TEXT NOT NULL,
            PlanId TEXT NOT NULL,
            UNIQUE (BackendId, Id),
            FOREIGN KEY (BackendId, PlanId) REFERENCES plans(BackendId, Id) ON DELETE RESTRICT
        );
        CREATE TABLE voucher_reservations (
            Id TEXT NOT NULL PRIMARY KEY,
            BackendId TEXT NOT NULL,
            BatchId TEXT NOT NULL,
            Username TEXT COLLATE BINARY NOT NULL,
            FOREIGN KEY (BackendId, BatchId) REFERENCES voucher_batches(BackendId, Id) ON DELETE RESTRICT,
            CONSTRAINT ck_voucher_username CHECK (length(Username) BETWEEN 1 AND 128 AND Username = trim(Username))
        );
        CREATE UNIQUE INDEX IX_voucher_reservations_BackendId_Username ON voucher_reservations(BackendId, Username);
        """;

    // Index-only migration: accelerate FK checks and lookup of batches and reservations.
    private const string SchemaV2 = """
        CREATE INDEX IX_voucher_batches_BackendId_PlanId ON voucher_batches(BackendId, PlanId);
        CREATE INDEX IX_voucher_reservations_BackendId_BatchId ON voucher_reservations(BackendId, BatchId);
        """;

    // Only encrypted envelopes are stored. No plaintext credential column.
    private const string SchemaV3 = """
        CREATE TABLE router_credentials (
            RouterId TEXT NOT NULL PRIMARY KEY REFERENCES routers(Id) ON DELETE RESTRICT,
            UsernameEnvelope BLOB NOT NULL CHECK (typeof(UsernameEnvelope)='blob' AND length(UsernameEnvelope)>0),
            PasswordEnvelope BLOB NOT NULL CHECK (typeof(PasswordEnvelope)='blob' AND length(PasswordEnvelope)>0)
        );
        """;

    private const string SchemaV4 = """
        CREATE TABLE audit_events (
            Id TEXT NOT NULL PRIMARY KEY,
            OccurredUtc TEXT NOT NULL,
            Kind INTEGER NOT NULL CHECK (Kind IN (1,2,3,4)),
            SubjectId TEXT,
            CHECK ((Kind IN (1,2) AND SubjectId IS NOT NULL)
                OR (Kind IN (3,4) AND SubjectId IS NULL))
        );
        CREATE INDEX IX_audit_events_OccurredUtc ON audit_events(OccurredUtc, Id);
        CREATE TRIGGER audit_no_update BEFORE UPDATE ON audit_events
            BEGIN SELECT RAISE(ABORT, 'Audit events are append-only'); END;
        CREATE TRIGGER audit_no_delete BEFORE DELETE ON audit_events
            BEGIN SELECT RAISE(ABORT, 'Audit events are append-only'); END;
        """;

    // Durable one-shot dispatch claims. Acknowledged is NOT confirmed/printable.
    private const string SchemaV5 = """
        CREATE TABLE um6_create_journal (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES voucher_reservations(Id) ON DELETE RESTRICT,
            BackendId TEXT NOT NULL REFERENCES backends(Id) ON DELETE RESTRICT,
            RouterId TEXT NOT NULL REFERENCES routers(Id) ON DELETE RESTRICT,
            Customer TEXT COLLATE BINARY NOT NULL CHECK (length(Customer) BETWEEN 1 AND 128 AND Customer=trim(Customer)),
            Username TEXT COLLATE BINARY NOT NULL CHECK (length(Username) BETWEEN 1 AND 128 AND Username=trim(Username)),
            State INTEGER NOT NULL CHECK (State IN (1,2,3,4)),
            UNIQUE(RouterId, Customer, Username)
        );
        CREATE TRIGGER um6_create_insert_guard BEFORE INSERT ON um6_create_journal
        WHEN NEW.State != 1 OR NOT EXISTS (
            SELECT 1 FROM voucher_reservations v JOIN backends b ON b.Id=v.BackendId
            WHERE v.Id=NEW.ReservationId AND v.BackendId=NEW.BackendId
              AND b.RouterId=NEW.RouterId AND b.Kind=2 AND v.Username=NEW.Username)
        BEGIN SELECT RAISE(ABORT,'Invalid UM6 creation reservation'); END;
        CREATE TRIGGER um6_create_update_guard BEFORE UPDATE ON um6_create_journal
        WHEN NEW.ReservationId IS NOT OLD.ReservationId OR NEW.BackendId IS NOT OLD.BackendId
          OR NEW.RouterId IS NOT OLD.RouterId OR NEW.Customer IS NOT OLD.Customer
          OR NEW.Username IS NOT OLD.Username OR NOT (
            (OLD.State=1 AND NEW.State=2) OR (OLD.State=2 AND NEW.State IN (3,4)))
        BEGIN SELECT RAISE(ABORT,'Invalid UM6 creation transition'); END;
        CREATE TRIGGER um6_create_no_delete BEFORE DELETE ON um6_create_journal
        BEGIN SELECT RAISE(ABORT,'UM6 creation evidence is retained'); END;
        """;

    // Explicit locally provisioned trust configuration. No automatic enrollment or rotation.
    private const string SchemaV6 = """
        CREATE TABLE router_targets (
            RouterId TEXT NOT NULL PRIMARY KEY REFERENCES routers(Id) ON DELETE RESTRICT,
            Host TEXT COLLATE BINARY NOT NULL CHECK (length(Host) BETWEEN 1 AND 253),
            Port INTEGER NOT NULL CHECK (Port BETWEEN 1 AND 65535),
            CertificateName TEXT COLLATE BINARY NOT NULL CHECK (length(CertificateName) BETWEEN 1 AND 253),
            LeafSha256 TEXT COLLATE BINARY NOT NULL UNIQUE CHECK (length(LeafSha256)=64 AND LeafSha256 NOT GLOB '*[^0-9A-F]*'),
            TrustedRootDer BLOB NOT NULL CHECK (typeof(TrustedRootDer)='blob' AND length(TrustedRootDer) BETWEEN 1 AND 65536),
            UNIQUE(Host,Port)
        );
        CREATE TRIGGER router_target_no_update BEFORE UPDATE ON router_targets
        BEGIN SELECT RAISE(ABORT,'Explicit target rotation is not implemented'); END;
        CREATE TRIGGER router_target_no_delete BEFORE DELETE ON router_targets
        BEGIN SELECT RAISE(ABORT,'Router target evidence is retained'); END;
        """;

    // Durable explicit profile and target intent. Not proof of remote assignment.
    private const string SchemaV7 = """
        CREATE TABLE um6_create_intents (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um6_create_journal(ReservationId) ON DELETE RESTRICT,
            BatchId TEXT NOT NULL REFERENCES voucher_batches(Id) ON DELETE RESTRICT,
            PlanId TEXT NOT NULL REFERENCES plans(Id) ON DELETE RESTRICT,
            PlanName TEXT COLLATE BINARY NOT NULL CHECK(length(PlanName) BETWEEN 1 AND 128),
            LeafSha256 TEXT COLLATE BINARY NOT NULL CHECK(length(LeafSha256)=64 AND LeafSha256 NOT GLOB '*[^0-9A-F]*'),
            ProfileOwner TEXT COLLATE BINARY NOT NULL CHECK(length(ProfileOwner) BETWEEN 1 AND 128 AND ProfileOwner=trim(ProfileOwner)),
            ProfileName TEXT COLLATE BINARY NOT NULL CHECK(length(ProfileName) BETWEEN 1 AND 128 AND ProfileName=trim(ProfileName))
        );
        CREATE TRIGGER um6_intent_insert_guard BEFORE INSERT ON um6_create_intents
        WHEN NOT EXISTS (
            SELECT 1 FROM um6_create_journal j
            JOIN voucher_reservations v ON v.Id=j.ReservationId AND v.BackendId=j.BackendId AND v.Username=j.Username
            JOIN backends b ON b.Id=j.BackendId AND b.RouterId=j.RouterId AND b.Kind=2
            JOIN voucher_batches batch ON batch.Id=v.BatchId AND batch.BackendId=j.BackendId
            JOIN plans p ON p.Id=batch.PlanId AND p.BackendId=j.BackendId
            JOIN router_targets t ON t.RouterId=j.RouterId
            WHERE j.ReservationId=NEW.ReservationId AND j.State=1
              AND batch.Id=NEW.BatchId AND p.Id=NEW.PlanId AND p.Name=NEW.PlanName
              AND t.LeafSha256=NEW.LeafSha256)
        BEGIN SELECT RAISE(ABORT,'Invalid bound creation intent'); END;
        CREATE TRIGGER um6_intent_no_update BEFORE UPDATE ON um6_create_intents
        BEGIN SELECT RAISE(ABORT,'Creation intent is immutable'); END;
        CREATE TRIGGER um6_intent_no_delete BEFORE DELETE ON um6_create_intents
        BEGIN SELECT RAISE(ABORT,'Creation intent is retained'); END;
        """;

    // Explicit encrypted password (including intentionally empty password).
    private const string SchemaV8 = """
        CREATE TABLE um6_voucher_secrets (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um6_create_intents(ReservationId) ON DELETE RESTRICT,
            PasswordEnvelope BLOB NOT NULL CHECK(typeof(PasswordEnvelope)='blob' AND length(PasswordEnvelope) BETWEEN 1 AND 20513)
        );
        CREATE TRIGGER um6_secret_insert_guard BEFORE INSERT ON um6_voucher_secrets
        WHEN NOT EXISTS (
            SELECT 1 FROM um6_create_intents i JOIN um6_create_journal j ON j.ReservationId=i.ReservationId
            WHERE i.ReservationId=NEW.ReservationId AND j.State=1)
        BEGIN SELECT RAISE(ABORT,'Prepared creation intent required'); END;
        CREATE TRIGGER um6_secret_no_update BEFORE UPDATE ON um6_voucher_secrets
        BEGIN SELECT RAISE(ABORT,'Voucher secret is immutable'); END;
        CREATE TRIGGER um6_secret_no_delete BEFORE DELETE ON um6_voucher_secrets
        BEGIN SELECT RAISE(ABORT,'Voucher secret evidence is retained'); END;
        """;

    // Separate immutable acknowledgement and matching disabled readback evidence.
    // Neither changes the journal's non-rearmable acknowledgement state.
    private const string SchemaV9 = """
        CREATE TABLE um6_create_evidence (
            ReservationId TEXT NOT NULL REFERENCES um6_create_intents(ReservationId) ON DELETE RESTRICT,
            Kind INTEGER NOT NULL CHECK(Kind IN (1,2)),
            RemoteId TEXT COLLATE BINARY CHECK(RemoteId IS NULL OR (
                typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33 AND
                substr(RemoteId,1,1)='*' AND substr(RemoteId,2) NOT GLOB '*[^0-9a-fA-F]*')),
            CHECK(Kind=1 OR RemoteId IS NOT NULL),
            PRIMARY KEY(ReservationId,Kind)
        );
        CREATE TRIGGER um6_evidence_insert_guard BEFORE INSERT ON um6_create_evidence
        WHEN NOT EXISTS (
            SELECT 1 FROM um6_create_journal j
            JOIN um6_create_intents i ON i.ReservationId=j.ReservationId
            JOIN voucher_reservations v ON v.Id=j.ReservationId AND v.BackendId=j.BackendId AND v.Username=j.Username
            JOIN backends b ON b.Id=j.BackendId AND b.RouterId=j.RouterId AND b.Kind=2
            JOIN voucher_batches batch ON batch.Id=v.BatchId AND batch.Id=i.BatchId AND batch.BackendId=j.BackendId
            JOIN plans p ON p.Id=batch.PlanId AND p.Id=i.PlanId AND p.BackendId=j.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=j.RouterId AND t.LeafSha256=i.LeafSha256
            JOIN um6_voucher_secrets secret ON secret.ReservationId=j.ReservationId
            WHERE j.ReservationId=NEW.ReservationId AND j.State=4)
        OR (NEW.Kind=2 AND NOT EXISTS (
            SELECT 1 FROM um6_create_evidence ack WHERE ack.ReservationId=NEW.ReservationId
              AND ack.Kind=1 AND (ack.RemoteId IS NULL OR ack.RemoteId=NEW.RemoteId)))
        BEGIN SELECT RAISE(ABORT,'Invalid UM6 creation evidence'); END;
        CREATE TRIGGER um6_evidence_no_update BEFORE UPDATE ON um6_create_evidence
        BEGIN SELECT RAISE(ABORT,'Creation evidence is immutable'); END;
        CREATE TRIGGER um6_evidence_no_delete BEFORE DELETE ON um6_create_evidence
        BEGIN SELECT RAISE(ABORT,'Creation evidence is retained'); END;
        """;

    // Positive recovery observation is independent of a creation acknowledgement.
    private const string SchemaV10 = """
        CREATE TABLE um6_recovery_evidence (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um6_create_intents(ReservationId) ON DELETE RESTRICT,
            StateAtObservation INTEGER NOT NULL CHECK(StateAtObservation IN (2,3,4)),
            RemoteId TEXT COLLATE BINARY NOT NULL CHECK(
                typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33 AND
                instr(RemoteId,char(0))=0 AND substr(RemoteId,1,1)='*' AND
                substr(RemoteId,2) NOT GLOB '*[^0-9a-fA-F]*')
        );
        CREATE TRIGGER um6_recovery_insert_guard BEFORE INSERT ON um6_recovery_evidence
        WHEN NOT EXISTS (
            SELECT 1 FROM um6_create_journal j
            JOIN um6_create_intents i ON i.ReservationId=j.ReservationId
            JOIN voucher_reservations v ON v.Id=j.ReservationId AND v.BackendId=j.BackendId AND v.Username=j.Username
            JOIN backends b ON b.Id=j.BackendId AND b.RouterId=j.RouterId AND b.Kind=2
            JOIN voucher_batches batch ON batch.Id=v.BatchId AND batch.Id=i.BatchId AND batch.BackendId=j.BackendId
            JOIN plans p ON p.Id=batch.PlanId AND p.Id=i.PlanId AND p.BackendId=j.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=j.RouterId AND t.LeafSha256=i.LeafSha256
            JOIN um6_voucher_secrets secret ON secret.ReservationId=j.ReservationId
            WHERE j.ReservationId=NEW.ReservationId AND j.State=NEW.StateAtObservation)
        OR EXISTS (SELECT 1 FROM um6_create_evidence e WHERE e.ReservationId=NEW.ReservationId
            AND e.RemoteId IS NOT NULL AND e.RemoteId<>NEW.RemoteId)
        BEGIN SELECT RAISE(ABORT,'Invalid UM6 recovery evidence'); END;
        CREATE TRIGGER um6_recovery_no_update BEFORE UPDATE ON um6_recovery_evidence
        BEGIN SELECT RAISE(ABORT,'Recovery evidence is immutable'); END;
        CREATE TRIGGER um6_recovery_no_delete BEFORE DELETE ON um6_recovery_evidence
        BEGIN SELECT RAISE(ABORT,'Recovery evidence is retained'); END;
        CREATE TRIGGER um6_recovery_consistency_guard BEFORE INSERT ON um6_create_evidence
        WHEN NEW.RemoteId IS NOT NULL AND EXISTS (
            SELECT 1 FROM um6_recovery_evidence r WHERE r.ReservationId=NEW.ReservationId
                AND r.RemoteId<>NEW.RemoteId)
        BEGIN SELECT RAISE(ABORT,'Creation evidence conflicts with recovery evidence'); END;
        """;

    // Local one-shot profile-link dispatch journal, independent of account creation.
    private const string SchemaV11 = """
        CREATE TABLE um6_profile_link_journal (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um6_create_intents(ReservationId) ON DELETE RESTRICT,
            RemoteId TEXT COLLATE BINARY NOT NULL CHECK(
                typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33 AND
                instr(RemoteId,char(0))=0 AND substr(RemoteId,1,1)='*' AND
                substr(RemoteId,2) NOT GLOB '*[^0-9a-fA-F]*'),
            State INTEGER NOT NULL CHECK(State IN (2,3,4))
        );
        CREATE TRIGGER um6_profile_link_insert_guard BEFORE INSERT ON um6_profile_link_journal
        WHEN NEW.State<>2 OR NOT EXISTS (
            SELECT 1 FROM um6_create_journal j
            JOIN um6_create_intents i ON i.ReservationId=j.ReservationId
            JOIN voucher_reservations v ON v.Id=j.ReservationId AND v.BackendId=j.BackendId AND v.Username=j.Username
            JOIN backends b ON b.Id=j.BackendId AND b.RouterId=j.RouterId AND b.Kind=2
            JOIN voucher_batches batch ON batch.Id=v.BatchId AND batch.Id=i.BatchId AND batch.BackendId=j.BackendId
            JOIN plans p ON p.Id=batch.PlanId AND p.Id=i.PlanId AND p.BackendId=j.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=j.RouterId AND t.LeafSha256=i.LeafSha256
            JOIN um6_voucher_secrets secret ON secret.ReservationId=j.ReservationId
            WHERE j.ReservationId=NEW.ReservationId AND j.State IN (3,4)
            AND (EXISTS (SELECT 1 FROM um6_recovery_evidence r
                    WHERE r.ReservationId=j.ReservationId AND r.RemoteId=NEW.RemoteId)
                OR EXISTS (SELECT 1 FROM um6_create_evidence e
                    WHERE e.ReservationId=j.ReservationId AND e.Kind=2 AND e.RemoteId=NEW.RemoteId))
            AND NOT EXISTS (SELECT 1 FROM um6_create_evidence e
                WHERE e.ReservationId=j.ReservationId AND e.RemoteId IS NOT NULL AND e.RemoteId<>NEW.RemoteId)
            AND NOT EXISTS (SELECT 1 FROM um6_recovery_evidence r
                WHERE r.ReservationId=j.ReservationId AND r.RemoteId<>NEW.RemoteId))
        BEGIN SELECT RAISE(ABORT,'Invalid UM6 profile link claim'); END;
        CREATE TRIGGER um6_profile_link_update_guard BEFORE UPDATE ON um6_profile_link_journal
        WHEN NEW.ReservationId IS NOT OLD.ReservationId OR NEW.RemoteId IS NOT OLD.RemoteId
            OR NOT (OLD.State=2 AND NEW.State IN (3,4))
        BEGIN SELECT RAISE(ABORT,'Invalid UM6 profile link transition'); END;
        CREATE TRIGGER um6_profile_link_no_delete BEFORE DELETE ON um6_profile_link_journal
        BEGIN SELECT RAISE(ABORT,'UM6 profile link evidence is retained'); END;
        """;

    // Immutable UM7 preparation only; dispatch and secret claims are separate.
    private const string SchemaV12 = """
        CREATE TABLE um7_create_intents (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES voucher_reservations(Id) ON DELETE RESTRICT,
            BackendId TEXT NOT NULL REFERENCES backends(Id) ON DELETE RESTRICT,
            RouterId TEXT NOT NULL REFERENCES routers(Id) ON DELETE RESTRICT,
            BatchId TEXT NOT NULL REFERENCES voucher_batches(Id) ON DELETE RESTRICT,
            PlanId TEXT NOT NULL REFERENCES plans(Id) ON DELETE RESTRICT,
            Username TEXT COLLATE BINARY NOT NULL CHECK(typeof(Username)='text' AND length(Username) BETWEEN 1 AND 128 AND Username=trim(Username) AND instr(Username,char(0))=0),
            PlanName TEXT COLLATE BINARY NOT NULL CHECK(typeof(PlanName)='text' AND length(PlanName) BETWEEN 1 AND 128 AND instr(PlanName,char(0))=0),
            LeafSha256 TEXT COLLATE BINARY NOT NULL CHECK(length(LeafSha256)=64 AND LeafSha256 NOT GLOB '*[^0-9A-F]*'),
            ProfileName TEXT COLLATE BINARY NOT NULL CHECK(typeof(ProfileName)='text' AND length(ProfileName) BETWEEN 1 AND 128 AND ProfileName=trim(ProfileName) AND instr(ProfileName,char(0))=0),
            GroupName TEXT COLLATE BINARY NOT NULL CHECK(typeof(GroupName)='text' AND length(GroupName) BETWEEN 1 AND 128 AND GroupName=trim(GroupName) AND instr(GroupName,char(0))=0),
            UNIQUE(RouterId,Username)
        );
        CREATE TRIGGER um7_intent_insert_guard BEFORE INSERT ON um7_create_intents
        WHEN NOT EXISTS (
            SELECT 1 FROM voucher_reservations v
            JOIN backends b ON b.Id=v.BackendId AND b.Kind=3
            JOIN voucher_batches batch ON batch.Id=v.BatchId AND batch.BackendId=v.BackendId
            JOIN plans p ON p.Id=batch.PlanId AND p.BackendId=v.BackendId
            JOIN router_targets t ON t.RouterId=b.RouterId
            WHERE v.Id=NEW.ReservationId AND v.BackendId=NEW.BackendId AND b.RouterId=NEW.RouterId
                AND v.Username=NEW.Username AND batch.Id=NEW.BatchId AND p.Id=NEW.PlanId
                AND p.Name=NEW.PlanName AND t.LeafSha256=NEW.LeafSha256
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=v.Id))
        BEGIN SELECT RAISE(ABORT,'Invalid UM7 creation intent'); END;
        CREATE TRIGGER um7_intent_no_update BEFORE UPDATE ON um7_create_intents
        BEGIN SELECT RAISE(ABORT,'UM7 creation intent is immutable'); END;
        CREATE TRIGGER um7_intent_no_delete BEFORE DELETE ON um7_create_intents
        BEGIN SELECT RAISE(ABORT,'UM7 creation intent is retained'); END;
        CREATE TRIGGER um7_intent_exclude_um6 BEFORE INSERT ON um6_create_journal
        WHEN EXISTS (SELECT 1 FROM um7_create_intents i WHERE i.ReservationId=NEW.ReservationId)
        BEGIN SELECT RAISE(ABORT,'Reservation already bound to UM7'); END;
        """;

    private const string SchemaV13 = """
        CREATE TABLE um7_voucher_secrets (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um7_create_intents(ReservationId) ON DELETE RESTRICT,
            PasswordEnvelope BLOB NOT NULL CHECK(typeof(PasswordEnvelope)='blob' AND length(PasswordEnvelope) BETWEEN 1 AND 20513)
        );
        CREATE TRIGGER um7_secret_insert_guard BEFORE INSERT ON um7_voucher_secrets
        WHEN NOT EXISTS (
            SELECT 1 FROM um7_create_intents i
            JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
            JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
            JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
            JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
            WHERE i.ReservationId=NEW.ReservationId
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId))
        BEGIN SELECT RAISE(ABORT,'Valid UM7 creation intent required'); END;
        CREATE TRIGGER um7_secret_no_update BEFORE UPDATE ON um7_voucher_secrets
        BEGIN SELECT RAISE(ABORT,'UM7 voucher secret is immutable'); END;
        CREATE TRIGGER um7_secret_no_delete BEFORE DELETE ON um7_voucher_secrets
        BEGIN SELECT RAISE(ABORT,'UM7 voucher secret evidence is retained'); END;
        """;

    // Durable one-shot claim. Acknowledgement is intentionally not supported
    // until there is a qualified wire receipt and retained evidence.
    private const string SchemaV14 = """
        CREATE TABLE um7_create_claims (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um7_voucher_secrets(ReservationId) ON DELETE RESTRICT,
            State INTEGER NOT NULL CHECK(typeof(State)='integer' AND State IN (2,3))
        );
        CREATE TRIGGER um7_claim_insert_guard BEFORE INSERT ON um7_create_claims
        WHEN NEW.State<>2 OR NOT EXISTS (
            SELECT 1 FROM um7_create_intents i
            JOIN um7_voucher_secrets secret ON secret.ReservationId=i.ReservationId
            JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
            JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
            JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
            JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
            WHERE i.ReservationId=NEW.ReservationId
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId))
        BEGIN SELECT RAISE(ABORT,'Invalid UM7 creation claim'); END;
        CREATE TRIGGER um7_claim_update_guard BEFORE UPDATE ON um7_create_claims
        WHEN NEW.ReservationId IS NOT OLD.ReservationId OR NOT (OLD.State=2 AND NEW.State=3)
        BEGIN SELECT RAISE(ABORT,'Invalid UM7 creation claim transition'); END;
        CREATE TRIGGER um7_claim_no_delete BEFORE DELETE ON um7_create_claims
        BEGIN SELECT RAISE(ABORT,'UM7 creation claim is retained'); END;
        """;

    // An acknowledgement is a separate immutable protocol receipt, not
    // confirmation of remote creation or permission to activate/print.
    private const string SchemaV15 = """
        CREATE TABLE um7_create_acknowledgements (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um7_create_claims(ReservationId) ON DELETE RESTRICT,
            RemoteId TEXT COLLATE BINARY CHECK(RemoteId IS NULL OR
                (typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33
                    AND substr(RemoteId,1,1)='*' AND substr(RemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'
                    AND instr(RemoteId,char(0))=0))
        );
        CREATE TRIGGER um7_ack_insert_guard BEFORE INSERT ON um7_create_acknowledgements
        WHEN NOT EXISTS (
            SELECT 1 FROM um7_create_claims claim
            JOIN um7_create_intents i ON i.ReservationId=claim.ReservationId
            JOIN um7_voucher_secrets secret ON secret.ReservationId=i.ReservationId
            JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
            JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
            JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
            JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
            WHERE claim.ReservationId=NEW.ReservationId AND claim.State=2
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId))
        BEGIN SELECT RAISE(ABORT,'Valid UM7 in-flight claim required'); END;
        CREATE TRIGGER um7_ack_no_update BEFORE UPDATE ON um7_create_acknowledgements
        BEGIN SELECT RAISE(ABORT,'UM7 acknowledgement is immutable'); END;
        CREATE TRIGGER um7_ack_no_delete BEFORE DELETE ON um7_create_acknowledgements
        BEGIN SELECT RAISE(ABORT,'UM7 acknowledgement is retained'); END;
        CREATE TRIGGER um7_ack_exclude_indeterminate BEFORE UPDATE ON um7_create_claims
        WHEN EXISTS (SELECT 1 FROM um7_create_acknowledgements a WHERE a.ReservationId=OLD.ReservationId)
        BEGIN SELECT RAISE(ABORT,'UM7 acknowledgement already retained'); END;
        """;

    // Positive historical observation, not current authorization.
    private const string SchemaV16 = """
        CREATE TABLE um7_disabled_observations (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um7_create_acknowledgements(ReservationId) ON DELETE RESTRICT,
            RemoteId TEXT COLLATE BINARY NOT NULL CHECK(typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33
                AND substr(RemoteId,1,1)='*' AND substr(RemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'
                AND instr(RemoteId,char(0))=0)
        );
        CREATE TRIGGER um7_observation_insert_guard BEFORE INSERT ON um7_disabled_observations
        WHEN NOT EXISTS (
            SELECT 1
            FROM um7_create_intents i
            JOIN um7_create_claims claim ON claim.ReservationId=i.ReservationId AND claim.State=2
            JOIN um7_create_acknowledgements a ON a.ReservationId=i.ReservationId
            JOIN um7_voucher_secrets secret ON secret.ReservationId=i.ReservationId
            JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
            JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
            JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
            JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
            WHERE i.ReservationId=NEW.ReservationId AND (a.RemoteId IS NULL OR a.RemoteId=NEW.RemoteId)
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId))
        BEGIN SELECT RAISE(ABORT,'Matching UM7 acknowledgement and scope required'); END;
        CREATE TRIGGER um7_observation_no_update BEFORE UPDATE ON um7_disabled_observations
        BEGIN SELECT RAISE(ABORT,'UM7 disabled observation is immutable'); END;
        CREATE TRIGGER um7_observation_no_delete BEFORE DELETE ON um7_disabled_observations
        BEGIN SELECT RAISE(ABORT,'UM7 disabled observation is retained'); END;
        """;

    // Historical positive recovery evidence is independent of acknowledgement.
    private const string SchemaV17 = """
        CREATE TABLE um7_recovery_evidence (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um7_create_claims(ReservationId) ON DELETE RESTRICT,
            StateAtObservation INTEGER NOT NULL CHECK(typeof(StateAtObservation)='integer' AND StateAtObservation IN (2,3)),
            RemoteId TEXT COLLATE BINARY NOT NULL CHECK(typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33
                AND substr(RemoteId,1,1)='*' AND substr(RemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'
                AND instr(RemoteId,char(0))=0)
        );
        CREATE TRIGGER um7_recovery_insert_guard BEFORE INSERT ON um7_recovery_evidence
        WHEN NOT EXISTS (
            SELECT 1 FROM um7_create_intents i
            JOIN um7_create_claims claim ON claim.ReservationId=i.ReservationId AND claim.State=NEW.StateAtObservation
            JOIN um7_voucher_secrets secret ON secret.ReservationId=i.ReservationId
            JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
            JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
            JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
            JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
            WHERE i.ReservationId=NEW.ReservationId
                AND NOT EXISTS (SELECT 1 FROM um7_create_acknowledgements a WHERE a.ReservationId=i.ReservationId)
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId))
        BEGIN SELECT RAISE(ABORT,'Valid unacknowledged UM7 claim required'); END;
        CREATE TRIGGER um7_recovery_no_update BEFORE UPDATE ON um7_recovery_evidence
        BEGIN SELECT RAISE(ABORT,'UM7 recovery evidence is immutable'); END;
        CREATE TRIGGER um7_recovery_no_delete BEFORE DELETE ON um7_recovery_evidence
        BEGIN SELECT RAISE(ABORT,'UM7 recovery evidence is retained'); END;
        CREATE TRIGGER um7_recovery_exclude_ack BEFORE INSERT ON um7_create_acknowledgements
        WHEN EXISTS (SELECT 1 FROM um7_recovery_evidence r WHERE r.ReservationId=NEW.ReservationId)
        BEGIN SELECT RAISE(ABORT,'UM7 recovery evidence already retained'); END;
        """;

    // Durable local one-shot reservation; never authorizes a router command.
    private const string SchemaV18 = """
        CREATE TABLE um7_profile_link_claims (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um7_create_intents(ReservationId) ON DELETE RESTRICT,
            AccountRemoteId TEXT COLLATE BINARY NOT NULL CHECK(typeof(AccountRemoteId)='text' AND length(AccountRemoteId) BETWEEN 2 AND 33
                AND substr(AccountRemoteId,1,1)='*' AND substr(AccountRemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'
                AND instr(AccountRemoteId,char(0))=0),
            ProfileRemoteId TEXT COLLATE BINARY NOT NULL CHECK(typeof(ProfileRemoteId)='text' AND length(ProfileRemoteId) BETWEEN 2 AND 33
                AND substr(ProfileRemoteId,1,1)='*' AND substr(ProfileRemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'
                AND instr(ProfileRemoteId,char(0))=0),
            GroupRemoteId TEXT COLLATE BINARY NOT NULL CHECK(typeof(GroupRemoteId)='text' AND length(GroupRemoteId) BETWEEN 2 AND 33
                AND substr(GroupRemoteId,1,1)='*' AND substr(GroupRemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'
                AND instr(GroupRemoteId,char(0))=0),
            State INTEGER NOT NULL CHECK(typeof(State)='integer' AND State IN (2,3))
        );
        CREATE TRIGGER um7_link_insert_guard BEFORE INSERT ON um7_profile_link_claims
        WHEN NEW.State<>2 OR EXISTS (SELECT 1 FROM um7_profile_link_claims l WHERE l.ReservationId=NEW.ReservationId)
        OR NOT EXISTS (
            SELECT 1
            FROM um7_create_intents i
            JOIN um7_create_claims claim ON claim.ReservationId=i.ReservationId AND claim.State IN (2,3)
            JOIN um7_voucher_secrets secret ON secret.ReservationId=i.ReservationId
            JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
            JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
            JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
            JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
            LEFT JOIN um7_create_acknowledgements a ON a.ReservationId=i.ReservationId
            LEFT JOIN um7_disabled_observations o ON o.ReservationId=i.ReservationId
            LEFT JOIN um7_recovery_evidence r ON r.ReservationId=i.ReservationId
            WHERE i.ReservationId=NEW.ReservationId AND COALESCE(o.RemoteId,r.RemoteId)=NEW.AccountRemoteId
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId)
                AND ((o.ReservationId IS NOT NULL AND a.ReservationId IS NOT NULL AND claim.State=2
                      AND (a.RemoteId IS NULL OR a.RemoteId=o.RemoteId) AND r.ReservationId IS NULL)
                    OR (r.ReservationId IS NOT NULL AND a.ReservationId IS NULL AND o.ReservationId IS NULL
                        AND (r.StateAtObservation=2 OR (r.StateAtObservation=3 AND claim.State=3)))))
        BEGIN SELECT RAISE(ABORT,'Valid positive UM7 creation evidence required'); END;
        CREATE TRIGGER um7_link_update_guard BEFORE UPDATE ON um7_profile_link_claims
        WHEN NEW.ReservationId IS NOT OLD.ReservationId OR NEW.AccountRemoteId IS NOT OLD.AccountRemoteId
            OR NEW.ProfileRemoteId IS NOT OLD.ProfileRemoteId OR NEW.GroupRemoteId IS NOT OLD.GroupRemoteId
            OR NOT (OLD.State=2 AND NEW.State=3)
        BEGIN SELECT RAISE(ABORT,'Invalid UM7 profile link claim transition'); END;
        CREATE TRIGGER um7_link_no_delete BEFORE DELETE ON um7_profile_link_claims
        BEGIN SELECT RAISE(ABORT,'UM7 profile link claim is retained'); END;
        """;

    // Immutable protocol receipt, not proof of assignment or activation.
    private const string SchemaV19 = """
        CREATE TABLE um7_profile_link_acknowledgements (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um7_profile_link_claims(ReservationId) ON DELETE RESTRICT,
            RemoteId TEXT COLLATE BINARY CHECK(RemoteId IS NULL OR
                (typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33
                    AND substr(RemoteId,1,1)='*' AND substr(RemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'
                    AND instr(RemoteId,char(0))=0))
        );
        CREATE TRIGGER um7_link_ack_insert_guard BEFORE INSERT ON um7_profile_link_acknowledgements
        WHEN EXISTS (SELECT 1 FROM um7_profile_link_acknowledgements a WHERE a.ReservationId=NEW.ReservationId)
        OR NOT EXISTS (
            SELECT 1
            FROM um7_create_intents i
            JOIN um7_profile_link_claims l ON l.ReservationId=i.ReservationId AND l.State=2
            JOIN um7_create_claims claim ON claim.ReservationId=i.ReservationId AND claim.State IN (2,3)
            JOIN um7_voucher_secrets secret ON secret.ReservationId=i.ReservationId
            JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
            JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
            JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
            JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
            LEFT JOIN um7_create_acknowledgements a ON a.ReservationId=i.ReservationId
            LEFT JOIN um7_disabled_observations o ON o.ReservationId=i.ReservationId
            LEFT JOIN um7_recovery_evidence r ON r.ReservationId=i.ReservationId
            WHERE i.ReservationId=NEW.ReservationId AND COALESCE(o.RemoteId,r.RemoteId)=l.AccountRemoteId
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId)
                AND ((o.ReservationId IS NOT NULL AND a.ReservationId IS NOT NULL AND claim.State=2
                      AND (a.RemoteId IS NULL OR a.RemoteId=o.RemoteId) AND r.ReservationId IS NULL)
                    OR (r.ReservationId IS NOT NULL AND a.ReservationId IS NULL AND o.ReservationId IS NULL
                        AND (r.StateAtObservation=2 OR (r.StateAtObservation=3 AND claim.State=3)))))
        BEGIN SELECT RAISE(ABORT,'Valid in-flight UM7 profile link claim required'); END;
        CREATE TRIGGER um7_link_ack_no_update BEFORE UPDATE ON um7_profile_link_acknowledgements
        BEGIN SELECT RAISE(ABORT,'UM7 profile link acknowledgement is immutable'); END;
        CREATE TRIGGER um7_link_ack_no_delete BEFORE DELETE ON um7_profile_link_acknowledgements
        BEGIN SELECT RAISE(ABORT,'UM7 profile link acknowledgement is retained'); END;
        CREATE TRIGGER um7_link_ack_exclude_indeterminate BEFORE UPDATE ON um7_profile_link_claims
        WHEN EXISTS (SELECT 1 FROM um7_profile_link_acknowledgements a WHERE a.ReservationId=OLD.ReservationId)
        BEGIN SELECT RAISE(ABORT,'UM7 profile link acknowledgement already retained'); END;
        """;

    // Historical assignment identity, not evidence of current entitlement.
    private const string SchemaV20 = """
        CREATE TABLE um7_profile_link_observations (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um7_profile_link_acknowledgements(ReservationId) ON DELETE RESTRICT,
            RemoteId TEXT COLLATE BINARY NOT NULL CHECK(typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33
                AND substr(RemoteId,1,1)='*' AND substr(RemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'
                AND instr(RemoteId,char(0))=0)
        );
        CREATE TRIGGER um7_link_observation_insert_guard BEFORE INSERT ON um7_profile_link_observations
        WHEN EXISTS (SELECT 1 FROM um7_profile_link_observations WHERE ReservationId=NEW.ReservationId)
        OR NOT EXISTS (
            SELECT 1
            FROM um7_create_intents i
            JOIN um7_profile_link_claims l ON l.ReservationId=i.ReservationId AND l.State=2
            JOIN um7_profile_link_acknowledgements receipt ON receipt.ReservationId=l.ReservationId
            JOIN um7_create_claims claim ON claim.ReservationId=i.ReservationId AND claim.State IN (2,3)
            JOIN um7_voucher_secrets secret ON secret.ReservationId=i.ReservationId
            JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
            JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
            JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
            JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
            LEFT JOIN um7_create_acknowledgements a ON a.ReservationId=i.ReservationId
            LEFT JOIN um7_disabled_observations o ON o.ReservationId=i.ReservationId
            LEFT JOIN um7_recovery_evidence r ON r.ReservationId=i.ReservationId
            WHERE i.ReservationId=NEW.ReservationId AND COALESCE(o.RemoteId,r.RemoteId)=l.AccountRemoteId
                AND (receipt.RemoteId IS NULL OR receipt.RemoteId=NEW.RemoteId)
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId)
                AND ((o.ReservationId IS NOT NULL AND a.ReservationId IS NOT NULL AND claim.State=2
                      AND (a.RemoteId IS NULL OR a.RemoteId=o.RemoteId) AND r.ReservationId IS NULL)
                    OR (r.ReservationId IS NOT NULL AND a.ReservationId IS NULL AND o.ReservationId IS NULL
                        AND (r.StateAtObservation=2 OR (r.StateAtObservation=3 AND claim.State=3)))))
        BEGIN SELECT RAISE(ABORT,'Valid acknowledged UM7 profile link scope required'); END;
        CREATE TRIGGER um7_link_observation_no_update BEFORE UPDATE ON um7_profile_link_observations
        BEGIN SELECT RAISE(ABORT,'UM7 profile link observation is immutable'); END;
        CREATE TRIGGER um7_link_observation_no_delete BEFORE DELETE ON um7_profile_link_observations
        BEGIN SELECT RAISE(ABORT,'UM7 profile link observation is retained'); END;
        """;

    // Historical recovery evidence is independent of the protocol receipt.
    private const string SchemaV21 = """
        CREATE TABLE um7_profile_link_recovery (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um7_profile_link_claims(ReservationId) ON DELETE RESTRICT,
            StateAtObservation INTEGER NOT NULL CHECK(typeof(StateAtObservation)='integer' AND StateAtObservation IN (2,3)),
            RemoteId TEXT COLLATE BINARY NOT NULL CHECK(typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33
                AND substr(RemoteId,1,1)='*' AND substr(RemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'
                AND instr(RemoteId,char(0))=0)
        );
        CREATE TRIGGER um7_link_recovery_insert_guard BEFORE INSERT ON um7_profile_link_recovery
        WHEN EXISTS (SELECT 1 FROM um7_profile_link_recovery WHERE ReservationId=NEW.ReservationId)
        OR NOT EXISTS (
            SELECT 1
            FROM um7_create_intents i
            JOIN um7_profile_link_claims l ON l.ReservationId=i.ReservationId AND l.State=NEW.StateAtObservation
            JOIN um7_create_claims claim ON claim.ReservationId=i.ReservationId AND claim.State IN (2,3)
            JOIN um7_voucher_secrets secret ON secret.ReservationId=i.ReservationId
            JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
            JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
            JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
            JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
            JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
            LEFT JOIN um7_create_acknowledgements a ON a.ReservationId=i.ReservationId
            LEFT JOIN um7_disabled_observations o ON o.ReservationId=i.ReservationId
            LEFT JOIN um7_recovery_evidence r ON r.ReservationId=i.ReservationId
            WHERE i.ReservationId=NEW.ReservationId AND COALESCE(o.RemoteId,r.RemoteId)=l.AccountRemoteId
                AND NOT EXISTS (SELECT 1 FROM um7_profile_link_acknowledgements receipt WHERE receipt.ReservationId=l.ReservationId)
                AND NOT EXISTS (SELECT 1 FROM um7_profile_link_observations obs WHERE obs.ReservationId=l.ReservationId)
                AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId)
                AND ((o.ReservationId IS NOT NULL AND a.ReservationId IS NOT NULL AND claim.State=2
                      AND (a.RemoteId IS NULL OR a.RemoteId=o.RemoteId) AND r.ReservationId IS NULL)
                    OR (r.ReservationId IS NOT NULL AND a.ReservationId IS NULL AND o.ReservationId IS NULL
                        AND (r.StateAtObservation=2 OR (r.StateAtObservation=3 AND claim.State=3)))))
        BEGIN SELECT RAISE(ABORT,'Valid uncertain UM7 link scope required'); END;
        CREATE TRIGGER um7_link_recovery_no_update BEFORE UPDATE ON um7_profile_link_recovery
        BEGIN SELECT RAISE(ABORT,'UM7 link recovery is immutable'); END;
        CREATE TRIGGER um7_link_recovery_no_delete BEFORE DELETE ON um7_profile_link_recovery
        BEGIN SELECT RAISE(ABORT,'UM7 link recovery is retained'); END;
        CREATE TRIGGER um7_link_recovery_exclude_ack BEFORE INSERT ON um7_profile_link_acknowledgements
        WHEN EXISTS (SELECT 1 FROM um7_profile_link_recovery r WHERE r.ReservationId=NEW.ReservationId)
        BEGIN SELECT RAISE(ABORT,'UM7 link recovery evidence already retained'); END;
        """;

    // One independently reviewed immutable qualification baseline per plan.
    // Changing a baseline requires a new plan identity, not overwriting history.
    private const string SchemaV22 = """
        CREATE TABLE um7_expected_policies (
            PlanId TEXT NOT NULL PRIMARY KEY REFERENCES plans(Id) ON DELETE RESTRICT,
            BackendId TEXT NOT NULL,
            RouterId TEXT NOT NULL,
            PlanName TEXT COLLATE BINARY NOT NULL,
            LeafSha256 TEXT COLLATE BINARY NOT NULL,
            PolicyJson TEXT COLLATE BINARY NOT NULL CHECK(typeof(PolicyJson)='text'
                AND length(PolicyJson) BETWEEN 2 AND 65536 AND instr(PolicyJson,char(0))=0),
            FOREIGN KEY(BackendId,PlanId) REFERENCES plans(BackendId,Id) ON DELETE RESTRICT
        );
        CREATE TRIGGER um7_expected_policy_insert_guard BEFORE INSERT ON um7_expected_policies
        WHEN EXISTS (SELECT 1 FROM um7_expected_policies WHERE PlanId=NEW.PlanId)
            OR NOT EXISTS (
                SELECT 1 FROM plans p
                JOIN backends b ON b.Id=p.BackendId AND b.Kind=3 AND b.RouterId=NEW.RouterId
                JOIN router_targets t ON t.RouterId=b.RouterId AND t.LeafSha256=NEW.LeafSha256
                WHERE p.Id=NEW.PlanId AND p.BackendId=NEW.BackendId AND p.Name=NEW.PlanName)
        BEGIN SELECT RAISE(ABORT,'Valid unique bound UM7 expected policy required'); END;
        CREATE TRIGGER um7_expected_policy_no_update BEFORE UPDATE ON um7_expected_policies
        BEGIN SELECT RAISE(ABORT,'UM7 expected policy is immutable'); END;
        CREATE TRIGGER um7_expected_policy_no_delete BEFORE DELETE ON um7_expected_policies
        BEGIN SELECT RAISE(ABORT,'UM7 expected policy is retained'); END;
        """;

    // Group policy is independently registered for the retained plan baseline.
    private const string SchemaV23 = """
        CREATE TABLE um7_expected_group_policies (
            PlanId TEXT NOT NULL PRIMARY KEY REFERENCES um7_expected_policies(PlanId) ON DELETE RESTRICT,
            GroupName TEXT COLLATE BINARY NOT NULL CHECK(typeof(GroupName)='text' AND length(GroupName) BETWEEN 1 AND 128),
            GroupRemoteId TEXT COLLATE BINARY NOT NULL CHECK(typeof(GroupRemoteId)='text' AND length(GroupRemoteId) BETWEEN 2 AND 33
                AND substr(GroupRemoteId,1,1)='*' AND substr(GroupRemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'),
            OuterAuths TEXT COLLATE BINARY NOT NULL CHECK(typeof(OuterAuths)='text' AND length(CAST(OuterAuths AS BLOB)) BETWEEN 1 AND 512 AND instr(OuterAuths,char(0))=0),
            InnerAuths TEXT COLLATE BINARY NOT NULL CHECK(typeof(InnerAuths)='text' AND length(CAST(InnerAuths AS BLOB))<=512 AND instr(InnerAuths,char(0))=0),
            Attributes TEXT COLLATE BINARY NOT NULL CHECK(typeof(Attributes)='text' AND length(CAST(Attributes AS BLOB))<=4096 AND instr(Attributes,char(0))=0)
        );
        CREATE TRIGGER um7_expected_group_insert_guard BEFORE INSERT ON um7_expected_group_policies
        WHEN EXISTS (SELECT 1 FROM um7_expected_group_policies WHERE PlanId=NEW.PlanId)
            OR NOT EXISTS (
                SELECT 1 FROM um7_expected_policies e
                JOIN plans p ON p.Id=e.PlanId AND p.BackendId=e.BackendId AND p.Name=e.PlanName
                JOIN backends b ON b.Id=e.BackendId AND b.Kind=3 AND b.RouterId=e.RouterId
                JOIN router_targets t ON t.RouterId=e.RouterId AND t.LeafSha256=e.LeafSha256
                WHERE e.PlanId=NEW.PlanId AND json_valid(e.PolicyJson)
                    AND json_extract(e.PolicyJson,'$.GroupName')=NEW.GroupName COLLATE BINARY
                    AND json_extract(e.PolicyJson,'$.GroupRemoteId')=NEW.GroupRemoteId COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'Valid unique bound UM7 expected group policy required'); END;
        CREATE TRIGGER um7_expected_group_no_update BEFORE UPDATE ON um7_expected_group_policies
        BEGIN SELECT RAISE(ABORT,'UM7 expected group policy is immutable'); END;
        CREATE TRIGGER um7_expected_group_no_delete BEFORE DELETE ON um7_expected_group_policies
        BEGIN SELECT RAISE(ABORT,'UM7 expected group policy is retained'); END;
        """;

    // The supported individual policy is uniform within an explicitly reviewed
    // plan. No individual caller or attribute overrides are enrolled.
    private const string SchemaV24 = """
        CREATE TABLE um7_expected_individual_policies (
            PlanId TEXT NOT NULL PRIMARY KEY REFERENCES um7_expected_group_policies(PlanId) ON DELETE RESTRICT,
            SharedUsers INTEGER NOT NULL CHECK(typeof(SharedUsers)='integer' AND SharedUsers BETWEEN 1 AND 2147483647)
        );
        CREATE TRIGGER um7_expected_individual_insert_guard BEFORE INSERT ON um7_expected_individual_policies
        WHEN EXISTS (SELECT 1 FROM um7_expected_individual_policies WHERE PlanId=NEW.PlanId)
            OR NOT EXISTS (
                SELECT 1 FROM um7_expected_group_policies g
                JOIN um7_expected_policies e ON e.PlanId=g.PlanId
                JOIN plans p ON p.Id=e.PlanId AND p.BackendId=e.BackendId AND p.Name=e.PlanName
                JOIN backends b ON b.Id=e.BackendId AND b.Kind=3 AND b.RouterId=e.RouterId
                JOIN router_targets t ON t.RouterId=e.RouterId AND t.LeafSha256=e.LeafSha256
                WHERE g.PlanId=NEW.PlanId AND json_valid(e.PolicyJson)
                    AND json_extract(e.PolicyJson,'$.GroupName')=g.GroupName COLLATE BINARY
                    AND json_extract(e.PolicyJson,'$.GroupRemoteId')=g.GroupRemoteId COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'Valid unique bound UM7 expected individual policy required'); END;
        CREATE TRIGGER um7_expected_individual_no_update BEFORE UPDATE ON um7_expected_individual_policies
        BEGIN SELECT RAISE(ABORT,'UM7 expected individual policy is immutable'); END;
        CREATE TRIGGER um7_expected_individual_no_delete BEFORE DELETE ON um7_expected_individual_policies
        BEGIN SELECT RAISE(ABORT,'UM7 expected individual policy is retained'); END;
        """;

    // Durable local preparation only; never a dispatch claim or permission.
    private const string SchemaV25 = """
        CREATE TABLE um7_activation_preparations (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um7_profile_link_claims(ReservationId) ON DELETE RESTRICT,
            AssignmentRemoteId TEXT COLLATE BINARY NOT NULL CHECK(typeof(AssignmentRemoteId)='text'
                AND length(AssignmentRemoteId) BETWEEN 2 AND 33 AND substr(AssignmentRemoteId,1,1)='*'
                AND substr(AssignmentRemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*' AND instr(AssignmentRemoteId,char(0))=0)
        );
        CREATE TRIGGER um7_activation_preparation_insert_guard BEFORE INSERT ON um7_activation_preparations
        WHEN EXISTS (SELECT 1 FROM um7_activation_preparations WHERE ReservationId=NEW.ReservationId)
            OR NOT EXISTS (
                SELECT 1 FROM um7_create_intents i
                JOIN um7_profile_link_claims l ON l.ReservationId=i.ReservationId
                JOIN um7_expected_policies e ON e.PlanId=i.PlanId AND e.BackendId=i.BackendId
                    AND e.RouterId=i.RouterId AND e.PlanName=i.PlanName AND e.LeafSha256=i.LeafSha256
                JOIN um7_expected_group_policies g ON g.PlanId=e.PlanId AND g.GroupName=i.GroupName
                    AND g.GroupRemoteId=l.GroupRemoteId
                JOIN um7_expected_individual_policies u ON u.PlanId=e.PlanId
                JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.Username=i.Username
                    AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId
                JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
                JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
                JOIN backends b ON b.Id=i.BackendId AND b.Kind=3 AND b.RouterId=i.RouterId
                JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
                LEFT JOIN um7_profile_link_acknowledgements a ON a.ReservationId=l.ReservationId
                LEFT JOIN um7_profile_link_observations o ON o.ReservationId=l.ReservationId
                LEFT JOIN um7_profile_link_recovery r ON r.ReservationId=l.ReservationId
                WHERE i.ReservationId=NEW.ReservationId AND json_valid(e.PolicyJson)
                    AND json_extract(e.PolicyJson,'$.Policy.Profile.Name')=i.ProfileName COLLATE BINARY
                    AND json_extract(e.PolicyJson,'$.Policy.Profile.RemoteId')=l.ProfileRemoteId COLLATE BINARY
                    AND ((l.State=2 AND a.ReservationId IS NOT NULL AND o.RemoteId=NEW.AssignmentRemoteId
                          AND (a.RemoteId IS NULL OR a.RemoteId=o.RemoteId) AND r.ReservationId IS NULL)
                         OR (a.ReservationId IS NULL AND o.ReservationId IS NULL AND r.RemoteId=NEW.AssignmentRemoteId
                             AND (r.StateAtObservation=2 OR (r.StateAtObservation=3 AND l.State=3)))))
        BEGIN SELECT RAISE(ABORT,'Valid unique bound UM7 activation preparation required'); END;
        CREATE TRIGGER um7_activation_preparation_no_update BEFORE UPDATE ON um7_activation_preparations
        BEGIN SELECT RAISE(ABORT,'UM7 activation preparation is immutable'); END;
        CREATE TRIGGER um7_activation_preparation_no_delete BEFORE DELETE ON um7_activation_preparations
        BEGIN SELECT RAISE(ABORT,'UM7 activation preparation is retained'); END;
        """;

    // Isolated qualification simulation only, never a production dispatch claim.
    private const string SchemaV26 = """
        CREATE TABLE um7_activation_qualification_claims (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um7_activation_preparations(ReservationId) ON DELETE RESTRICT,
            AssignmentRemoteId TEXT COLLATE BINARY NOT NULL CHECK(typeof(AssignmentRemoteId)='text'
                AND length(AssignmentRemoteId) BETWEEN 2 AND 33 AND substr(AssignmentRemoteId,1,1)='*'
                AND substr(AssignmentRemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*' AND instr(AssignmentRemoteId,char(0))=0),
            EvidenceSha256 TEXT COLLATE BINARY NOT NULL CHECK(typeof(EvidenceSha256)='text'
                AND length(EvidenceSha256)=64 AND EvidenceSha256 NOT GLOB '*[^0-9A-F]*'
                AND EvidenceSha256<>replace(hex(zeroblob(32)),' ','') AND instr(EvidenceSha256,char(0))=0),
            State INTEGER NOT NULL CHECK(typeof(State)='integer' AND State IN (2,3))
        );
        CREATE TRIGGER um7_activation_qualification_insert_guard BEFORE INSERT ON um7_activation_qualification_claims
        WHEN NEW.State<>2 OR EXISTS (SELECT 1 FROM um7_activation_qualification_claims WHERE ReservationId=NEW.ReservationId)
            OR NOT EXISTS (SELECT 1 FROM um7_activation_preparations p WHERE p.ReservationId=NEW.ReservationId
                AND p.AssignmentRemoteId=NEW.AssignmentRemoteId)
        BEGIN SELECT RAISE(ABORT,'Valid unique UM7 qualification claim required'); END;
        CREATE TRIGGER um7_activation_qualification_update_guard BEFORE UPDATE ON um7_activation_qualification_claims
        WHEN NEW.ReservationId<>OLD.ReservationId OR NEW.AssignmentRemoteId<>OLD.AssignmentRemoteId
            OR NEW.EvidenceSha256<>OLD.EvidenceSha256 OR OLD.State<>2 OR NEW.State<>3
        BEGIN SELECT RAISE(ABORT,'UM7 qualification claim cannot be rearmed or replaced'); END;
        CREATE TRIGGER um7_activation_qualification_no_delete BEFORE DELETE ON um7_activation_qualification_claims
        BEGIN SELECT RAISE(ABORT,'UM7 qualification claim is retained'); END;
        """;

    // Offline isolated review only. One challenge per prepared reservation;
    // consumption is a historical record, never an activation capability.
    private const string SchemaV27 = """
        CREATE TABLE um7_review_challenges (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES um7_activation_preparations(ReservationId) ON DELETE RESTRICT,
            ChallengeId TEXT COLLATE BINARY NOT NULL UNIQUE CHECK(typeof(ChallengeId)='text'
                AND length(ChallengeId)=32 AND ChallengeId NOT GLOB '*[^0-9a-f]*'
                AND ChallengeId<>'00000000000000000000000000000000'),
            EvidenceSha256 TEXT COLLATE BINARY NOT NULL CHECK(typeof(EvidenceSha256)='text'
                AND length(EvidenceSha256)=64 AND EvidenceSha256 NOT GLOB '*[^0-9A-F]*'
                AND EvidenceSha256<>hex(zeroblob(32)) AND instr(EvidenceSha256,char(0))=0),
            ReviewerPin TEXT COLLATE BINARY NOT NULL CHECK(typeof(ReviewerPin)='text'
                AND length(ReviewerPin)=64 AND ReviewerPin NOT GLOB '*[^0-9A-F]*' AND ReviewerPin<>hex(zeroblob(32))),
            OperatorPin TEXT COLLATE BINARY NOT NULL CHECK(typeof(OperatorPin)='text'
                AND length(OperatorPin)=64 AND OperatorPin NOT GLOB '*[^0-9A-F]*' AND OperatorPin<>hex(zeroblob(32))
                AND OperatorPin<>ReviewerPin),
            ReviewerId TEXT COLLATE BINARY NOT NULL CHECK(typeof(ReviewerId)='text' AND length(ReviewerId) BETWEEN 1 AND 128
                AND ReviewerId NOT GLOB '*[^A-Za-z0-9._-]*' AND instr(ReviewerId,char(0))=0),
            OperatorId TEXT COLLATE BINARY NOT NULL CHECK(typeof(OperatorId)='text' AND length(OperatorId) BETWEEN 1 AND 128
                AND OperatorId NOT GLOB '*[^A-Za-z0-9._-]*' AND instr(OperatorId,char(0))=0
                AND OperatorId<>ReviewerId COLLATE NOCASE),
            IssuedTicks INTEGER NOT NULL CHECK(typeof(IssuedTicks)='integer' AND IssuedTicks BETWEEN 0 AND 3155378975999999999),
            ExpiresTicks INTEGER NOT NULL CHECK(typeof(ExpiresTicks)='integer' AND ExpiresTicks BETWEEN 1 AND 3155378975999999999
                AND ExpiresTicks>IssuedTicks AND ExpiresTicks-IssuedTicks<=3000000000),
            ApprovalSha256 TEXT COLLATE BINARY NULL CHECK(ApprovalSha256 IS NULL OR
                (typeof(ApprovalSha256)='text' AND length(ApprovalSha256)=64 AND ApprovalSha256 NOT GLOB '*[^0-9A-F]*'
                    AND ApprovalSha256<>hex(zeroblob(32)) AND instr(ApprovalSha256,char(0))=0))
        );
        CREATE TRIGGER um7_review_challenge_insert_guard BEFORE INSERT ON um7_review_challenges
        WHEN NEW.ApprovalSha256 IS NOT NULL OR EXISTS (SELECT 1 FROM um7_review_challenges
                WHERE ReservationId=NEW.ReservationId OR ChallengeId=NEW.ChallengeId)
        BEGIN SELECT RAISE(ABORT,'Unique unconsumed UM7 review challenge required'); END;
        CREATE TRIGGER um7_review_challenge_update_guard BEFORE UPDATE ON um7_review_challenges
        WHEN NEW.ReservationId<>OLD.ReservationId OR NEW.ChallengeId<>OLD.ChallengeId
            OR NEW.EvidenceSha256<>OLD.EvidenceSha256 OR NEW.ReviewerPin<>OLD.ReviewerPin
            OR NEW.OperatorPin<>OLD.OperatorPin OR NEW.ReviewerId<>OLD.ReviewerId OR NEW.OperatorId<>OLD.OperatorId
            OR NEW.IssuedTicks<>OLD.IssuedTicks OR NEW.ExpiresTicks<>OLD.ExpiresTicks
            OR OLD.ApprovalSha256 IS NOT NULL OR NEW.ApprovalSha256 IS NULL
        BEGIN SELECT RAISE(ABORT,'UM7 review challenge cannot be rearmed or replaced'); END;
        CREATE TRIGGER um7_review_challenge_no_delete BEFORE DELETE ON um7_review_challenges
        BEGIN SELECT RAISE(ABORT,'UM7 review challenge is retained'); END;
        """;

    // Historical proof of atomic offline review consumption and qualification
    // claim creation. Legacy rows are never promoted by migration.
    private const string SchemaV28 = """
        CREATE TABLE um7_reviewed_activation_claims (
            ReservationId TEXT NOT NULL PRIMARY KEY,
            ChallengeId TEXT COLLATE BINARY NOT NULL UNIQUE,
            ApprovalSha256 TEXT COLLATE BINARY NOT NULL,
            FOREIGN KEY(ReservationId) REFERENCES um7_activation_qualification_claims(ReservationId) ON DELETE RESTRICT,
            FOREIGN KEY(ReservationId) REFERENCES um7_review_challenges(ReservationId) ON DELETE RESTRICT
        );
        CREATE TRIGGER um7_reviewed_claim_insert_guard BEFORE INSERT ON um7_reviewed_activation_claims
        WHEN EXISTS (SELECT 1 FROM um7_reviewed_activation_claims
                WHERE ReservationId=NEW.ReservationId OR ChallengeId=NEW.ChallengeId)
            OR NOT EXISTS (
                SELECT 1 FROM um7_review_challenges r
                JOIN um7_activation_qualification_claims q ON q.ReservationId=r.ReservationId
                JOIN um7_activation_preparations p ON p.ReservationId=q.ReservationId
                WHERE r.ReservationId=NEW.ReservationId AND r.ChallengeId=NEW.ChallengeId
                    AND r.ApprovalSha256=NEW.ApprovalSha256 AND r.EvidenceSha256=q.EvidenceSha256
                    AND q.AssignmentRemoteId=p.AssignmentRemoteId AND q.State=2)
        BEGIN SELECT RAISE(ABORT,'Matching unique consumed review and qualification claim required'); END;
        CREATE TRIGGER um7_reviewed_claim_no_update BEFORE UPDATE ON um7_reviewed_activation_claims
        BEGIN SELECT RAISE(ABORT,'UM7 reviewed qualification claim is immutable'); END;
        CREATE TRIGGER um7_reviewed_claim_no_delete BEFORE DELETE ON um7_reviewed_activation_claims
        BEGIN SELECT RAISE(ABORT,'UM7 reviewed qualification claim is retained'); END;
        """;

    // Local preparation only. No password, dispatch or activation capability.
    private const string SchemaV29 = """
        CREATE TABLE hotspot_create_intents (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES voucher_reservations(Id) ON DELETE RESTRICT,
            BackendId TEXT NOT NULL REFERENCES backends(Id) ON DELETE RESTRICT,
            RouterId TEXT NOT NULL REFERENCES routers(Id) ON DELETE RESTRICT,
            BatchId TEXT NOT NULL REFERENCES voucher_batches(Id) ON DELETE RESTRICT,
            PlanId TEXT NOT NULL REFERENCES plans(Id) ON DELETE RESTRICT,
            Username TEXT COLLATE BINARY NOT NULL CHECK(typeof(Username)='text' AND length(Username) BETWEEN 1 AND 128
                AND Username=trim(Username) AND substr(Username,1,1)<>'*' AND instr(Username,char(0))=0),
            PlanName TEXT COLLATE BINARY NOT NULL CHECK(typeof(PlanName)='text' AND length(PlanName) BETWEEN 1 AND 128 AND instr(PlanName,char(0))=0),
            LeafSha256 TEXT COLLATE BINARY NOT NULL CHECK(length(LeafSha256)=64 AND LeafSha256 NOT GLOB '*[^0-9A-F]*'),
            ProfileName TEXT COLLATE BINARY NOT NULL CHECK(typeof(ProfileName)='text' AND length(ProfileName) BETWEEN 1 AND 128
                AND ProfileName=trim(ProfileName) AND substr(ProfileName,1,1)<>'*' AND instr(ProfileName,char(0))=0),
            UNIQUE(RouterId,Username)
        );
        CREATE TRIGGER hotspot_intent_insert_guard BEFORE INSERT ON hotspot_create_intents
        WHEN EXISTS (SELECT 1 FROM hotspot_create_intents i
                WHERE i.ReservationId=NEW.ReservationId OR (i.RouterId=NEW.RouterId AND i.Username=NEW.Username))
            OR NOT EXISTS (
                SELECT 1 FROM voucher_reservations v
                JOIN backends b ON b.Id=v.BackendId AND b.Kind=1
                JOIN voucher_batches batch ON batch.Id=v.BatchId AND batch.BackendId=v.BackendId
                JOIN plans p ON p.Id=batch.PlanId AND p.BackendId=v.BackendId
                JOIN router_targets t ON t.RouterId=b.RouterId
                WHERE v.Id=NEW.ReservationId AND v.BackendId=NEW.BackendId AND b.RouterId=NEW.RouterId
                    AND v.Username=NEW.Username AND batch.Id=NEW.BatchId AND p.Id=NEW.PlanId
                    AND p.Name=NEW.PlanName AND t.LeafSha256=NEW.LeafSha256
                    AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=v.Id)
                    AND NOT EXISTS (SELECT 1 FROM um7_create_intents i WHERE i.ReservationId=v.Id))
        BEGIN SELECT RAISE(ABORT,'Invalid or duplicate Hotspot creation intent'); END;
        CREATE TRIGGER hotspot_intent_no_update BEFORE UPDATE ON hotspot_create_intents
        BEGIN SELECT RAISE(ABORT,'Hotspot creation intent is immutable'); END;
        CREATE TRIGGER hotspot_intent_no_delete BEFORE DELETE ON hotspot_create_intents
        BEGIN SELECT RAISE(ABORT,'Hotspot creation intent is retained'); END;
        CREATE TRIGGER hotspot_intent_exclude_um6 BEFORE INSERT ON um6_create_journal
        WHEN EXISTS (SELECT 1 FROM hotspot_create_intents i WHERE i.ReservationId=NEW.ReservationId)
        BEGIN SELECT RAISE(ABORT,'Reservation already bound to Hotspot'); END;
        CREATE TRIGGER hotspot_intent_exclude_um7 BEFORE INSERT ON um7_create_intents
        WHEN EXISTS (SELECT 1 FROM hotspot_create_intents i WHERE i.ReservationId=NEW.ReservationId)
        BEGIN SELECT RAISE(ABORT,'Reservation already bound to Hotspot'); END;
        """;

    // Explicit credential mode is authenticated by the envelope's purpose.
    private const string SchemaV30 = """
        CREATE TABLE hotspot_voucher_credentials (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES hotspot_create_intents(ReservationId) ON DELETE RESTRICT,
            Mode INTEGER NOT NULL CHECK(typeof(Mode)='integer' AND Mode IN (1,2)),
            Envelope BLOB NOT NULL CHECK(typeof(Envelope)='blob' AND length(Envelope) BETWEEN 1 AND 20513)
        );
        CREATE TRIGGER hotspot_credential_insert_guard BEFORE INSERT ON hotspot_voucher_credentials
        WHEN EXISTS (SELECT 1 FROM hotspot_voucher_credentials s WHERE s.ReservationId=NEW.ReservationId)
            OR NOT EXISTS (
                SELECT 1 FROM hotspot_create_intents i
                JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
                JOIN backends b ON b.Id=i.BackendId AND b.Kind=1 AND b.RouterId=i.RouterId
                JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
                JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
                JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
                WHERE i.ReservationId=NEW.ReservationId
                  AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId)
                  AND NOT EXISTS (SELECT 1 FROM um7_create_intents u WHERE u.ReservationId=i.ReservationId))
        BEGIN SELECT RAISE(ABORT,'Valid unique Hotspot intent required'); END;
        CREATE TRIGGER hotspot_credential_no_update BEFORE UPDATE ON hotspot_voucher_credentials
        BEGIN SELECT RAISE(ABORT,'Hotspot credential is immutable'); END;
        CREATE TRIGGER hotspot_credential_no_delete BEFORE DELETE ON hotspot_voucher_credentials
        BEGIN SELECT RAISE(ABORT,'Hotspot credential evidence is retained'); END;
        """;

    // One-shot local qualification claim. No remote success or retry state.
    private const string SchemaV31 = """
        CREATE TABLE hotspot_create_claims (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES hotspot_voucher_credentials(ReservationId) ON DELETE RESTRICT,
            State INTEGER NOT NULL CHECK(typeof(State)='integer' AND State IN (2,3))
        );
        CREATE TRIGGER hotspot_claim_insert_guard BEFORE INSERT ON hotspot_create_claims
        WHEN NEW.State<>2 OR EXISTS (SELECT 1 FROM hotspot_create_claims c WHERE c.ReservationId=NEW.ReservationId)
            OR NOT EXISTS (
                SELECT 1 FROM hotspot_voucher_credentials secret
                JOIN hotspot_create_intents i ON i.ReservationId=secret.ReservationId
                JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
                JOIN backends b ON b.Id=i.BackendId AND b.Kind=1 AND b.RouterId=i.RouterId
                JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
                JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
                JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
                WHERE i.ReservationId=NEW.ReservationId
                  AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId)
                  AND NOT EXISTS (SELECT 1 FROM um7_create_intents u WHERE u.ReservationId=i.ReservationId))
        BEGIN SELECT RAISE(ABORT,'Current unique Hotspot credential claim required'); END;
        CREATE TRIGGER hotspot_claim_transition_guard BEFORE UPDATE ON hotspot_create_claims
        WHEN NEW.ReservationId<>OLD.ReservationId OR OLD.State<>2 OR NEW.State<>3
        BEGIN SELECT RAISE(ABORT,'Hotspot claim cannot be rearmed or reassigned'); END;
        CREATE TRIGGER hotspot_claim_no_delete BEFORE DELETE ON hotspot_create_claims
        BEGIN SELECT RAISE(ABORT,'Hotspot claim evidence is retained'); END;
        """;

    // Existing v31 consumed claims remain unbound; never infer their server.
    private const string SchemaV32 = """
        CREATE TABLE hotspot_claim_servers (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES hotspot_voucher_credentials(ReservationId) ON DELETE RESTRICT,
            ServerName TEXT NOT NULL CHECK(typeof(ServerName)='text' AND length(ServerName) BETWEEN 1 AND 128
                AND ServerName=trim(ServerName) AND substr(ServerName,1,1)<>'*'
                AND lower(ServerName)<>'all' AND instr(ServerName,char(0))=0)
        );
        CREATE TRIGGER hotspot_claim_server_insert_guard BEFORE INSERT ON hotspot_claim_servers
        WHEN EXISTS (SELECT 1 FROM hotspot_claim_servers s WHERE s.ReservationId=NEW.ReservationId)
            OR EXISTS (SELECT 1 FROM hotspot_create_claims c WHERE c.ReservationId=NEW.ReservationId)
            OR NOT EXISTS (SELECT 1 FROM hotspot_voucher_credentials s WHERE s.ReservationId=NEW.ReservationId)
        BEGIN SELECT RAISE(ABORT,'New exact Hotspot server scope required'); END;
        CREATE TRIGGER hotspot_claim_server_no_update BEFORE UPDATE ON hotspot_claim_servers
        BEGIN SELECT RAISE(ABORT,'Hotspot server scope is immutable'); END;
        CREATE TRIGGER hotspot_claim_server_no_delete BEFORE DELETE ON hotspot_claim_servers
        BEGIN SELECT RAISE(ABORT,'Hotspot server scope is retained'); END;
        CREATE TRIGGER hotspot_claim_requires_server BEFORE INSERT ON hotspot_create_claims
        WHEN NOT EXISTS (SELECT 1 FROM hotspot_claim_servers s WHERE s.ReservationId=NEW.ReservationId)
        BEGIN SELECT RAISE(ABORT,'Hotspot claim requires explicit server scope'); END;
        """;

    // Acknowledgements are separate immutable facts, never activation evidence.
    private const string SchemaV33 = """
        CREATE TABLE hotspot_create_acknowledgements (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES hotspot_create_claims(ReservationId) ON DELETE RESTRICT,
            RemoteId TEXT NULL CHECK(RemoteId IS NULL OR
                (typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33
                AND substr(RemoteId,1,1)='*' AND substr(RemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'
                AND instr(RemoteId,char(0))=0))
        );
        CREATE TRIGGER hotspot_ack_insert_guard BEFORE INSERT ON hotspot_create_acknowledgements
        WHEN EXISTS (SELECT 1 FROM hotspot_create_acknowledgements a WHERE a.ReservationId=NEW.ReservationId)
            OR NOT EXISTS (
                SELECT 1 FROM hotspot_create_claims c
                JOIN hotspot_claim_servers s ON s.ReservationId=c.ReservationId
                JOIN hotspot_voucher_credentials secret ON secret.ReservationId=c.ReservationId
                JOIN hotspot_create_intents i ON i.ReservationId=c.ReservationId
                JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
                JOIN backends b ON b.Id=i.BackendId AND b.Kind=1 AND b.RouterId=i.RouterId
                JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
                JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
                JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
                WHERE c.ReservationId=NEW.ReservationId AND c.State=2
                  AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId)
                  AND NOT EXISTS (SELECT 1 FROM um7_create_intents u WHERE u.ReservationId=i.ReservationId))
        BEGIN SELECT RAISE(ABORT,'Current bound Hotspot acknowledgement required'); END;
        CREATE TRIGGER hotspot_ack_no_update BEFORE UPDATE ON hotspot_create_acknowledgements
        BEGIN SELECT RAISE(ABORT,'Hotspot acknowledgement is immutable'); END;
        CREATE TRIGGER hotspot_ack_no_delete BEFORE DELETE ON hotspot_create_acknowledgements
        BEGIN SELECT RAISE(ABORT,'Hotspot acknowledgement is retained'); END;
        CREATE TRIGGER hotspot_claim_ack_no_uncertainty BEFORE UPDATE ON hotspot_create_claims
        WHEN EXISTS (SELECT 1 FROM hotspot_create_acknowledgements a WHERE a.ReservationId=OLD.ReservationId)
        BEGIN SELECT RAISE(ABORT,'Acknowledged Hotspot claim cannot be changed'); END;
        """;

    // Historical positive readback evidence, not authorization to activate.
    private const string SchemaV34 = """
        CREATE TABLE hotspot_disabled_observations (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES hotspot_create_acknowledgements(ReservationId) ON DELETE RESTRICT,
            RemoteId TEXT NOT NULL CHECK(typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33
                AND substr(RemoteId,1,1)='*' AND substr(RemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'
                AND instr(RemoteId,char(0))=0)
        );
        CREATE TRIGGER hotspot_observation_insert_guard BEFORE INSERT ON hotspot_disabled_observations
        WHEN EXISTS (SELECT 1 FROM hotspot_disabled_observations o WHERE o.ReservationId=NEW.ReservationId)
            OR NOT EXISTS (
                SELECT 1 FROM hotspot_create_acknowledgements a
                JOIN hotspot_create_claims c ON c.ReservationId=a.ReservationId
                JOIN hotspot_claim_servers s ON s.ReservationId=c.ReservationId
                JOIN hotspot_voucher_credentials secret ON secret.ReservationId=c.ReservationId
                JOIN hotspot_create_intents i ON i.ReservationId=c.ReservationId
                JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
                JOIN backends b ON b.Id=i.BackendId AND b.Kind=1 AND b.RouterId=i.RouterId
                JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
                JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
                JOIN router_targets t ON t.RouterId=i.RouterId AND t.LeafSha256=i.LeafSha256
                WHERE a.ReservationId=NEW.ReservationId AND c.State=2
                  AND (a.RemoteId IS NULL OR a.RemoteId=NEW.RemoteId COLLATE BINARY)
                  AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId)
                  AND NOT EXISTS (SELECT 1 FROM um7_create_intents u WHERE u.ReservationId=i.ReservationId))
        BEGIN SELECT RAISE(ABORT,'Current acknowledged Hotspot identity required'); END;
        CREATE TRIGGER hotspot_observation_no_update BEFORE UPDATE ON hotspot_disabled_observations
        BEGIN SELECT RAISE(ABORT,'Hotspot observation is immutable'); END;
        CREATE TRIGGER hotspot_observation_no_delete BEFORE DELETE ON hotspot_disabled_observations
        BEGIN SELECT RAISE(ABORT,'Hotspot observation is retained'); END;
        """;

    // Positive independent evidence for a consumed claim without a wire receipt.
    private const string SchemaV35 = """
        CREATE TABLE hotspot_creation_recoveries (
            ReservationId TEXT NOT NULL PRIMARY KEY REFERENCES hotspot_create_claims(ReservationId) ON DELETE RESTRICT,
            RemoteId TEXT NOT NULL CHECK(typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33
                AND substr(RemoteId,1,1)='*' AND substr(RemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'
                AND instr(RemoteId,char(0))=0),
            ObservedState INTEGER NOT NULL CHECK(typeof(ObservedState)='integer' AND ObservedState IN (2,3))
        );
        CREATE TRIGGER hotspot_recovery_insert_guard BEFORE INSERT ON hotspot_creation_recoveries
        WHEN EXISTS (SELECT 1 FROM hotspot_creation_recoveries r WHERE r.ReservationId=NEW.ReservationId)
            OR EXISTS (SELECT 1 FROM hotspot_create_acknowledgements a WHERE a.ReservationId=NEW.ReservationId)
            OR NOT EXISTS (
                SELECT 1 FROM hotspot_create_claims c
                JOIN hotspot_claim_servers s ON s.ReservationId=c.ReservationId
                JOIN hotspot_voucher_credentials secret ON secret.ReservationId=c.ReservationId
                JOIN hotspot_create_intents i ON i.ReservationId=c.ReservationId
                JOIN voucher_reservations v ON v.Id=i.ReservationId AND v.BackendId=i.BackendId AND v.BatchId=i.BatchId AND v.Username=i.Username
                JOIN backends b ON b.Id=i.BackendId AND b.Kind=1 AND b.RouterId=i.RouterId
                JOIN voucher_batches batch ON batch.Id=i.BatchId AND batch.BackendId=i.BackendId AND batch.PlanId=i.PlanId
                JOIN plans p ON p.Id=i.PlanId AND p.BackendId=i.BackendId AND p.Name=i.PlanName
                JOIN router_targets t ON t.RouterId=b.RouterId AND t.LeafSha256=i.LeafSha256
                WHERE c.ReservationId=NEW.ReservationId AND c.State=NEW.ObservedState
                  AND NOT EXISTS (SELECT 1 FROM um6_create_journal j WHERE j.ReservationId=i.ReservationId)
                  AND NOT EXISTS (SELECT 1 FROM um7_create_intents u WHERE u.ReservationId=i.ReservationId))
        BEGIN SELECT RAISE(ABORT,'Current unacknowledged Hotspot scope required'); END;
        CREATE TRIGGER hotspot_recovery_no_update BEFORE UPDATE ON hotspot_creation_recoveries
        BEGIN SELECT RAISE(ABORT,'Hotspot recovery evidence is immutable'); END;
        CREATE TRIGGER hotspot_recovery_no_delete BEFORE DELETE ON hotspot_creation_recoveries
        BEGIN SELECT RAISE(ABORT,'Hotspot recovery evidence is retained'); END;
        CREATE TRIGGER hotspot_recovery_no_ack BEFORE INSERT ON hotspot_create_acknowledgements
        WHEN EXISTS (SELECT 1 FROM hotspot_creation_recoveries r WHERE r.ReservationId=NEW.ReservationId)
        BEGIN SELECT RAISE(ABORT,'Recovery evidence cannot become a wire acknowledgement'); END;
        """;

    // Local ordinary API intent history. No credential, TLS enrollment or dispatch permission.
    private const string SchemaV36 = """
        CREATE TABLE pppoe_disable_journal (
            OperationId TEXT NOT NULL PRIMARY KEY CHECK(length(OperationId)=36),
            RouterId TEXT NOT NULL REFERENCES routers(Id) ON DELETE RESTRICT,
            Host TEXT COLLATE BINARY NOT NULL CHECK(length(Host) BETWEEN 7 AND 15),
            Port INTEGER NOT NULL CHECK(typeof(Port)='integer' AND Port BETWEEN 1 AND 65535),
            Username TEXT COLLATE BINARY NOT NULL CHECK(length(Username) BETWEEN 1 AND 128 AND Username=trim(Username) AND substr(Username,1,1)<>'*' AND instr(Username,char(0))=0),
            RemoteId TEXT COLLATE NOCASE NOT NULL CHECK(length(RemoteId) BETWEEN 2 AND 33 AND substr(RemoteId,1,1)='*' AND substr(RemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*' AND instr(RemoteId,char(0))=0),
            ProfileName TEXT COLLATE BINARY NOT NULL CHECK(length(ProfileName) BETWEEN 1 AND 128 AND ProfileName=trim(ProfileName) AND substr(ProfileName,1,1)<>'*' AND instr(ProfileName,char(0))=0),
            State INTEGER NOT NULL CHECK(typeof(State)='integer' AND State IN (1,2,3,4)),
            UNIQUE(RouterId,Username), UNIQUE(Host,Port,Username),
            UNIQUE(RouterId,RemoteId), UNIQUE(Host,Port,RemoteId)
        );
        CREATE TRIGGER pppoe_disable_insert_guard BEFORE INSERT ON pppoe_disable_journal
        WHEN NEW.State<>1
            OR NOT EXISTS(SELECT 1 FROM backends b WHERE b.RouterId=NEW.RouterId AND b.Kind=4)
            OR EXISTS(SELECT 1 FROM pppoe_disable_journal j WHERE j.OperationId=NEW.OperationId
                OR (j.RouterId=NEW.RouterId AND (j.Host<>NEW.Host OR j.Port<>NEW.Port OR j.Username=NEW.Username OR j.RemoteId=NEW.RemoteId))
                OR (j.Host=NEW.Host AND j.Port=NEW.Port AND (j.RouterId<>NEW.RouterId OR j.Username=NEW.Username OR j.RemoteId=NEW.RemoteId)))
        BEGIN SELECT RAISE(ABORT,'Conflicting PPPoE local intent'); END;
        CREATE TRIGGER pppoe_disable_update_guard BEFORE UPDATE ON pppoe_disable_journal
        WHEN OLD.OperationId<>NEW.OperationId OR OLD.RouterId<>NEW.RouterId OR OLD.Host<>NEW.Host
            OR OLD.Port<>NEW.Port OR OLD.Username<>NEW.Username OR OLD.RemoteId COLLATE BINARY<>NEW.RemoteId COLLATE BINARY
            OR OLD.ProfileName<>NEW.ProfileName
            OR NOT ((OLD.State=1 AND NEW.State=2) OR (OLD.State=2 AND NEW.State IN (3,4)))
        BEGIN SELECT RAISE(ABORT,'Invalid PPPoE journal transition'); END;
        CREATE TRIGGER pppoe_disable_no_delete BEFORE DELETE ON pppoe_disable_journal
        BEGIN SELECT RAISE(ABORT,'PPPoE history is retained'); END;
        CREATE TRIGGER pppoe_disable_backend_no_delete BEFORE DELETE ON backends
        WHEN OLD.Kind=4 AND EXISTS(SELECT 1 FROM pppoe_disable_journal j WHERE j.RouterId=OLD.RouterId)
        BEGIN SELECT RAISE(ABORT,'PPPoE backend has retained intent history'); END;
        CREATE TRIGGER pppoe_disable_backend_no_move BEFORE UPDATE ON backends
        WHEN OLD.Kind=4 AND (NEW.RouterId<>OLD.RouterId OR NEW.Kind<>OLD.Kind)
            AND EXISTS(SELECT 1 FROM pppoe_disable_journal j WHERE j.RouterId=OLD.RouterId)
        BEGIN SELECT RAISE(ABORT,'PPPoE backend has retained intent history'); END;
        """;

    // Explicit ordinary API configuration, separate from pinned TLS trust.
    // Never synthesize enrollment from legacy operation rows.
    private const string SchemaV37 = """
        CREATE TABLE ordinary_api_targets (
            RouterId TEXT NOT NULL PRIMARY KEY REFERENCES routers(Id) ON DELETE RESTRICT
                CHECK(typeof(RouterId)='text' AND length(RouterId)=36),
            Host TEXT COLLATE BINARY NOT NULL CHECK(typeof(Host)='text' AND length(Host) BETWEEN 7 AND 15
                AND Host NOT GLOB '*[^0-9.]*'),
            Port INTEGER NOT NULL CHECK(typeof(Port)='integer' AND Port BETWEEN 1 AND 65535),
            UNIQUE(Host,Port)
        );
        CREATE TRIGGER ordinary_api_target_insert_guard BEFORE INSERT ON ordinary_api_targets
        WHEN EXISTS(SELECT 1 FROM ordinary_api_targets t WHERE t.RouterId=NEW.RouterId OR (t.Host=NEW.Host AND t.Port=NEW.Port))
            OR EXISTS(SELECT 1 FROM router_targets t WHERE t.RouterId=NEW.RouterId OR (t.Host=NEW.Host AND t.Port=NEW.Port))
            OR EXISTS(SELECT 1 FROM pppoe_disable_journal j WHERE
                (j.RouterId=NEW.RouterId AND (j.Host<>NEW.Host OR j.Port<>NEW.Port))
                OR (j.Host=NEW.Host AND j.Port=NEW.Port AND j.RouterId<>NEW.RouterId))
        BEGIN SELECT RAISE(ABORT,'Conflicting ordinary API target scope'); END;
        CREATE TRIGGER ordinary_api_target_no_update BEFORE UPDATE ON ordinary_api_targets
        BEGIN SELECT RAISE(ABORT,'Explicit target rotation is not implemented'); END;
        CREATE TRIGGER ordinary_api_target_no_delete BEFORE DELETE ON ordinary_api_targets
        BEGIN SELECT RAISE(ABORT,'Ordinary API target history is retained'); END;
        CREATE TRIGGER ordinary_api_exclude_tls BEFORE INSERT ON router_targets
        WHEN EXISTS(SELECT 1 FROM ordinary_api_targets t WHERE t.RouterId=NEW.RouterId OR (t.Host=NEW.Host AND t.Port=NEW.Port))
        BEGIN SELECT RAISE(ABORT,'Ordinary API enrollment already retained'); END;
        CREATE TRIGGER ordinary_api_journal_scope BEFORE INSERT ON pppoe_disable_journal
        WHEN EXISTS(SELECT 1 FROM ordinary_api_targets t WHERE
            (t.RouterId=NEW.RouterId AND (t.Host<>NEW.Host OR t.Port<>NEW.Port))
            OR (t.Host=NEW.Host AND t.Port=NEW.Port AND t.RouterId<>NEW.RouterId))
        BEGIN SELECT RAISE(ABORT,'Ordinary API enrollment differs from journal scope'); END;
        """;

    // Local credential provenance, not router authentication. Legacy credentials
    // remain unbound until explicit confirmation; raw changes invalidate proof.
    private const string SchemaV38 = """
        CREATE TABLE ordinary_api_credential_bindings (
            RouterId TEXT NOT NULL PRIMARY KEY REFERENCES ordinary_api_targets(RouterId) ON DELETE RESTRICT,
            Proof BLOB NOT NULL CHECK(typeof(Proof)='blob' AND length(Proof) BETWEEN 1 AND 20513),
            FOREIGN KEY(RouterId) REFERENCES router_credentials(RouterId) ON DELETE CASCADE
        );
        CREATE TRIGGER ordinary_api_binding_invalidate_update AFTER UPDATE ON router_credentials
        BEGIN DELETE FROM ordinary_api_credential_bindings WHERE RouterId=OLD.RouterId; END;
        CREATE TRIGGER ordinary_api_binding_invalidate_delete BEFORE DELETE ON router_credentials
        BEGIN DELETE FROM ordinary_api_credential_bindings WHERE RouterId=OLD.RouterId; END;
        CREATE TRIGGER ordinary_api_binding_invalidate_insert BEFORE INSERT ON router_credentials
        BEGIN DELETE FROM ordinary_api_credential_bindings WHERE RouterId=NEW.RouterId; END;
        """;

    // Local preparation only; no dispatch state or credentials.
    private const string SchemaV39 = """
        CREATE TABLE pppoe_create_intents (
            OperationId TEXT NOT NULL PRIMARY KEY CHECK(typeof(OperationId)='text' AND length(OperationId)=36),
            RouterId TEXT NOT NULL REFERENCES ordinary_api_targets(RouterId) ON DELETE RESTRICT,
            Host TEXT COLLATE BINARY NOT NULL CHECK(typeof(Host)='text' AND length(Host) BETWEEN 7 AND 15),
            Port INTEGER NOT NULL CHECK(typeof(Port)='integer' AND Port BETWEEN 1 AND 65535),
            Username TEXT COLLATE BINARY NOT NULL CHECK(typeof(Username)='text' AND length(Username) BETWEEN 1 AND 128),
            ProfileId TEXT COLLATE BINARY NOT NULL CHECK(typeof(ProfileId)='text' AND length(ProfileId) BETWEEN 2 AND 33),
            ProfileName TEXT COLLATE BINARY NOT NULL CHECK(typeof(ProfileName)='text' AND length(ProfileName) BETWEEN 1 AND 128),
            RateLimit TEXT CHECK(RateLimit IS NULL OR (typeof(RateLimit)='text' AND length(RateLimit)<=512)),
            OnlyOne TEXT CHECK(OnlyOne IS NULL OR OnlyOne IN ('','default','yes','no','true','false')),
            SessionTimeout TEXT CHECK(SessionTimeout IS NULL OR (typeof(SessionTimeout)='text' AND length(SessionTimeout)<=128)),
            IdleTimeout TEXT CHECK(IdleTimeout IS NULL OR (typeof(IdleTimeout)='text' AND length(IdleTimeout)<=128)),
            UNIQUE(RouterId,Username COLLATE NOCASE)
        );
        CREATE TRIGGER pppoe_create_insert_guard BEFORE INSERT ON pppoe_create_intents
        WHEN NOT EXISTS(SELECT 1 FROM ordinary_api_targets t WHERE t.RouterId=NEW.RouterId AND t.Host=NEW.Host AND t.Port=NEW.Port)
            OR NOT EXISTS(SELECT 1 FROM backends b WHERE b.RouterId=NEW.RouterId AND b.Kind=4)
            OR EXISTS(SELECT 1 FROM pppoe_create_intents i WHERE i.OperationId=NEW.OperationId
                OR (i.RouterId=NEW.RouterId AND i.Username=NEW.Username COLLATE NOCASE))
            OR EXISTS(SELECT 1 FROM pppoe_disable_journal j WHERE j.OperationId=NEW.OperationId
                OR (j.RouterId=NEW.RouterId AND (j.Host<>NEW.Host OR j.Port<>NEW.Port OR j.Username=NEW.Username COLLATE NOCASE))
                OR (j.Host=NEW.Host AND j.Port=NEW.Port AND j.RouterId<>NEW.RouterId))
        BEGIN SELECT RAISE(ABORT,'Conflicting PPPoE creation preparation'); END;
        CREATE TRIGGER pppoe_create_no_update BEFORE UPDATE ON pppoe_create_intents
        BEGIN SELECT RAISE(ABORT,'PPPoE creation preparation is immutable'); END;
        CREATE TRIGGER pppoe_create_no_delete BEFORE DELETE ON pppoe_create_intents
        BEGIN SELECT RAISE(ABORT,'PPPoE creation preparation is retained'); END;
        CREATE TRIGGER pppoe_create_exclude_disable BEFORE INSERT ON pppoe_disable_journal
        WHEN EXISTS(SELECT 1 FROM pppoe_create_intents i WHERE i.OperationId=NEW.OperationId
            OR (i.RouterId=NEW.RouterId AND (i.Host<>NEW.Host OR i.Port<>NEW.Port OR i.Username=NEW.Username COLLATE NOCASE))
            OR (i.Host=NEW.Host AND i.Port=NEW.Port AND i.RouterId<>NEW.RouterId))
        BEGIN SELECT RAISE(ABORT,'Conflicting PPPoE creation history'); END;
        CREATE TRIGGER pppoe_create_backend_no_delete BEFORE DELETE ON backends
        WHEN OLD.Kind=4 AND EXISTS(SELECT 1 FROM pppoe_create_intents i WHERE i.RouterId=OLD.RouterId)
        BEGIN SELECT RAISE(ABORT,'PPPoE backend has retained creation history'); END;
        CREATE TRIGGER pppoe_create_backend_no_move BEFORE UPDATE ON backends
        WHEN OLD.Kind=4 AND (NEW.RouterId<>OLD.RouterId OR NEW.Kind<>OLD.Kind)
            AND EXISTS(SELECT 1 FROM pppoe_create_intents i WHERE i.RouterId=OLD.RouterId)
        BEGIN SELECT RAISE(ABORT,'PPPoE backend has retained creation history'); END;
        """;
    // An immutable claim means a possible dispatch, never a confirmed creation.
    private const string SchemaV40 = """
        CREATE TABLE pppoe_create_claims (
            OperationId TEXT NOT NULL PRIMARY KEY REFERENCES pppoe_create_intents(OperationId) ON DELETE RESTRICT
                CHECK(typeof(OperationId)='text' AND length(OperationId)=36),
            ClaimId TEXT NOT NULL UNIQUE CHECK(typeof(ClaimId)='text' AND length(ClaimId)=36
                AND ClaimId<>'00000000-0000-0000-0000-000000000000')
        );
        CREATE TRIGGER pppoe_create_claim_insert_guard BEFORE INSERT ON pppoe_create_claims
        WHEN NOT EXISTS(SELECT 1 FROM pppoe_create_intents WHERE OperationId=NEW.OperationId)
            OR EXISTS(SELECT 1 FROM pppoe_create_claims WHERE OperationId=NEW.OperationId OR ClaimId=NEW.ClaimId COLLATE NOCASE)
        BEGIN SELECT RAISE(ABORT,'Conflicting PPPoE create claim'); END;
        CREATE TRIGGER pppoe_create_claim_no_update BEFORE UPDATE ON pppoe_create_claims
        BEGIN SELECT RAISE(ABORT,'PPPoE create claim is immutable'); END;
        CREATE TRIGGER pppoe_create_claim_no_delete BEFORE DELETE ON pppoe_create_claims
        BEGIN SELECT RAISE(ABORT,'PPPoE create claim is retained'); END;
        """;
    // The row itself records acknowledgement. A NULL returned ID is a bare
    // acknowledgement, not absence or permission to replay the claim.
    private const string SchemaV41 = """
        CREATE TABLE pppoe_create_acknowledgements (
            OperationId TEXT NOT NULL PRIMARY KEY REFERENCES pppoe_create_claims(OperationId) ON DELETE RESTRICT,
            ClaimId TEXT NOT NULL,
            ReturnedId TEXT,
            CHECK(ReturnedId IS NULL OR (typeof(ReturnedId)='text' AND length(ReturnedId) BETWEEN 2 AND 33
                AND substr(ReturnedId,1,1)='*' AND substr(ReturnedId,2) NOT GLOB '*[^0-9A-Fa-f]*'))
        );
        CREATE TRIGGER pppoe_create_ack_insert_guard BEFORE INSERT ON pppoe_create_acknowledgements
        WHEN NOT EXISTS(SELECT 1 FROM pppoe_create_claims WHERE OperationId=NEW.OperationId AND ClaimId=NEW.ClaimId)
            OR EXISTS(SELECT 1 FROM pppoe_create_acknowledgements WHERE OperationId=NEW.OperationId)
        BEGIN SELECT RAISE(ABORT,'Conflicting PPPoE acknowledgement'); END;
        CREATE TRIGGER pppoe_create_ack_no_update BEFORE UPDATE ON pppoe_create_acknowledgements
        BEGIN SELECT RAISE(ABORT,'PPPoE acknowledgement is immutable'); END;
        CREATE TRIGGER pppoe_create_ack_no_delete BEFORE DELETE ON pppoe_create_acknowledgements
        BEGIN SELECT RAISE(ABORT,'PPPoE acknowledgement is retained'); END;
        """;
    private const string SchemaV42 = """
        CREATE TABLE pppoe_create_observations (
            OperationId TEXT NOT NULL PRIMARY KEY REFERENCES pppoe_create_claims(OperationId) ON DELETE RESTRICT,
            ClaimId TEXT NOT NULL,
            RemoteId TEXT NOT NULL CHECK(typeof(RemoteId)='text' AND length(RemoteId) BETWEEN 2 AND 33
                AND substr(RemoteId,1,1)='*' AND substr(RemoteId,2) NOT GLOB '*[^0-9A-Fa-f]*'),
            ReturnedIdMatched INTEGER NOT NULL CHECK(typeof(ReturnedIdMatched)='integer' AND ReturnedIdMatched IN (0,1))
        );
        CREATE TRIGGER pppoe_create_observation_insert_guard BEFORE INSERT ON pppoe_create_observations
        WHEN NOT EXISTS(SELECT 1 FROM pppoe_create_claims WHERE OperationId=NEW.OperationId AND ClaimId=NEW.ClaimId)
            OR EXISTS(SELECT 1 FROM pppoe_create_observations WHERE OperationId=NEW.OperationId)
            OR NEW.ReturnedIdMatched<>EXISTS(SELECT 1 FROM pppoe_create_acknowledgements
                WHERE OperationId=NEW.OperationId AND ReturnedId IS NOT NULL)
            OR EXISTS(SELECT 1 FROM pppoe_create_acknowledgements
                WHERE OperationId=NEW.OperationId AND ReturnedId IS NOT NULL AND ReturnedId<>NEW.RemoteId)
        BEGIN SELECT RAISE(ABORT,'Conflicting PPPoE observation'); END;
        CREATE TRIGGER pppoe_create_observation_no_update BEFORE UPDATE ON pppoe_create_observations
        BEGIN SELECT RAISE(ABORT,'PPPoE observation is immutable'); END;
        CREATE TRIGGER pppoe_create_observation_no_delete BEFORE DELETE ON pppoe_create_observations
        BEGIN SELECT RAISE(ABORT,'PPPoE observation is retained'); END;
        CREATE TRIGGER pppoe_create_ack_no_late_receipt BEFORE INSERT ON pppoe_create_acknowledgements
        WHEN EXISTS(SELECT 1 FROM pppoe_create_observations WHERE OperationId=NEW.OperationId)
        BEGIN SELECT RAISE(ABORT,'A PPPoE recovery cannot acquire a receipt'); END;
        """;
}
