namespace MarketplaceHub.Domain;

public enum CapabilitySupportLevel { Supported, NotSupported, Unknown, TemporarilyUnavailable }

public sealed class PlatformCredential : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string CredentialType { get; set; }
    public required string ProtectedPayload { get; set; }
    public required string MaskedHint { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public long Version { get; set; } = 1;
}

// A live store in the installation's directory: it belongs to the workspace whose connection proved it (StoreClaims).
public sealed class StoreClaim
{
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    // STORE (the marketplace's store id or number) or KEY (the account's key or e-mail).
    public required string Kind { get; set; }
    public required string PlatformCode { get; set; }
    // A keyed digest: neither the store nor the key can be read from it.
    public required string Fingerprint { get; set; }
    public DateTimeOffset ClaimedAt { get; set; }
}

// The cost figures a workspace typed for one of its marketplace stores, for its own deal with the marketplace. Every figure is optional:
// null is the panel's own estimate, and no row at all is the same as a row of nulls. What the marketplace really charged wins over
// all of them (OwnStoreCosts). An own shop's costs are not here (StoreOrderCosts).
public sealed class StoreCostFigures : IConcurrencyVersioned
{
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    // The share of a sale the marketplace takes, VAT included.
    public decimal? CommissionRate { get; set; }
    // One parcel, one way, VAT included.
    public decimal? Cargo { get; set; }
    // The marketplace's fee per order (VAT included), or its share of the sale: a marketplace has one of the two.
    public decimal? ServiceFee { get; set; }
    public decimal? ServiceFeeRate { get; set; }
    // False: the shop pays nothing for a return's way back.
    public bool? PaysReturnCargo { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class PlatformCapability : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string Code { get; set; }
    public CapabilitySupportLevel SupportLevel { get; set; } = CapabilitySupportLevel.Unknown;
    public required string ApiVersion { get; set; }
    public required string Environment { get; set; }
    public required string StoreScope { get; set; }
    public string? SourceUrl { get; set; }
    public string? SourceVersion { get; set; }
    public string? RequiredScope { get; set; }
    public string? ConstraintsJson { get; set; }
    public string? EvidenceNote { get; set; }
    public string? FixtureChecksum { get; set; }
    public DateTimeOffset? VerifiedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class WebhookSubscription : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string RouteTokenHash { get; set; }
    public required string AuthenticationType { get; set; }
    public required string ProtectedVerifierSecret { get; set; }
    public string? ExternalSubscriptionId { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset? VerifiedAt { get; set; }
    public DateTimeOffset? LastReceivedAt { get; set; }
    // The connection public id in the address the marketplace calls, when it is not this connection's own: a
    // Hepsiburada definition prepared on another (test) connection and moved here keeps the address it was given.
    public Guid? RoutePublicId { get; set; }
    // Why and when a closed definition was closed (WebhookCloseReasons); null on rows closed before 23 Nov 2026 and on
    // open ones.
    public string? ClosedReason { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    // The last call the marketplace made to this definition's address while it was closed (refused with 404, kept at
    // most once a minute): the marketplace still uses it.
    public DateTimeOffset? LastRefusedAt { get; set; }
    public long Version { get; set; } = 1;
}

public static class WebhookCloseReasons
{
    // Webhook'u Kapat (or Bağlantıyı Sil) by the user.
    public const string Manual = "MANUAL";
    // Closed by Önceki Tanımı Geri Yükle, which made an older definition the active one.
    public const string RestoredOver = "RESTORED_OVER";
    // Closed when another connection's definition was moved here (Test Mağazasının Tanımını Kullan).
    public const string Replaced = "REPLACED";
    // A definition Pasife Al had closed, retired once another webhook was open.
    public const string Retired = "RETIRED";
}

public sealed class SyncCursor : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string ResourceType { get; set; }
    public string? OpaqueCursor { get; set; }
    public DateTimeOffset? LastModifiedWatermark { get; set; }
    public DateTimeOffset? LastCursorAdvancedAt { get; set; }
    public DateTimeOffset? CursorStagnantSince { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    // When a slice of a long run (Continue) last finished; LastSuccessAt moves only when the whole run completes.
    public DateTimeOffset? LastSliceAt { get; set; }
    // The moment up to which the flow's last COMPLETE run read everything it reads (a reconciliation tier: the end of its
    // last pass that finished without a failed read). Moves only on such a run; null until the first one.
    public DateTimeOffset? CoveredThrough { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? LastErrorAt { get; set; }
    public int ConsecutiveFailureCount { get; set; }
    public long? LastDurationMs { get; set; }
    public int LastRequestCount { get; set; }
    public int LastReceivedCount { get; set; }
    public int LastChangedCount { get; set; }
    public int LastInsertedCount { get; set; }
    public int LastUpdatedCount { get; set; }
    public int LastSkippedCount { get; set; }
    public int LastFailedCount { get; set; }
    public int LastRetryCount { get; set; }
    public int LastRateLimitCount { get; set; }
    public long Version { get; set; } = 1;
}

// An order or return claim a reconciliation ADDED: the main read and the webhooks had not brought it, so it measures what
// they miss (scan 4 Dec 2026, B6). Source: the tier that found it (ORDER_RECONCILE_SHORT, RETURN_RECONCILE_DAILY, ...;
// the job type when the job named no tier). MarketplaceCreatedAt: when the marketplace says the order was placed or the
// claim opened, null when it does not say; DelaySeconds: from then to InsertedAt, null when unknown. Read with SQL only.
public sealed class ReconciliationCatch
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string Kind { get; set; }
    public required string ExternalId { get; set; }
    public Guid RecordId { get; set; }
    public Guid? JobId { get; set; }
    public required string JobType { get; set; }
    public required string Source { get; set; }
    public DateTimeOffset? MarketplaceCreatedAt { get; set; }
    public DateTimeOffset InsertedAt { get; set; }
    public long? DelaySeconds { get; set; }
}

public static class ReconciliationCatchKinds
{
    public const string Order = "ORDER";
    public const string Return = "RETURN";
}

public sealed class ConnectionSyncPolicy : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string ResourceType { get; set; }
    public int IntervalSeconds { get; set; }
    public int OverlapSeconds { get; set; }
    public int JitterSeconds { get; set; }
    public bool Enabled { get; set; }
    // When the flow was last switched on (a user's save, or the scheduler creating it on); null for one switched on before
    // 7 Dec 2026. OrderReadStallPolicy counts a stalled order read from it, not from an older last read.
    public DateTimeOffset? EnabledAt { get; set; }
    // Set when a user saved the policy: the scheduler then never replaces its values with newer defaults.
    public bool UserDefined { get; set; }
    // Whether the read thins out while nothing happens (healthy notifications, no new question) and the interval it
    // thins out to; null keeps the application's (SyncCadencePolicy.DefaultIdleSeconds).
    public bool IdleBackoffEnabled { get; set; } = true;
    public int? IdleIntervalSeconds { get; set; }
    // When the scheduler last queued this policy's job, so it need not search the job table every pass.
    public DateTimeOffset? LastScheduledAt { get; set; }
    public long Version { get; set; } = 1;
}

// "Stok ve Fiyat Kontrolü" (FullStockReconcilePolicy): one run of a connection. PlannedJson is the ordered list of the units
// it walks (each unit a list of variant ids: one variant, or a PTT AVM product with all its variants), zero-stock first;
// Cursor is the next unit. The counts are the run's own (the send log keeps the lines). Operational data: a reset removes it.
public sealed class FullStockReconcileRun : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string Status { get; set; }
    public required string Trigger { get; set; }
    public Guid? RequestedByUserId { get; set; }
    public required string RequestKey { get; set; }
    public required string PlannedJson { get; set; }
    public int PlannedCount { get; set; }
    public int UnitCount { get; set; }
    public int ZeroCount { get; set; }
    public int NeverSentCount { get; set; }
    public int Cursor { get; set; }
    public int ProcessedCount { get; set; }
    public int SentCount { get; set; }
    public int AppliedCount { get; set; }
    public int RejectedCount { get; set; }
    public int UnknownCount { get; set; }
    // Lines of a batch that dropped out when it was sent (changed or refused by the build at that moment): neither sent nor refused.
    public int SkippedCount { get; set; }
    public int BatchSize { get; set; }
    public Guid? CurrentJobId { get; set; }
    public int CurrentJobLines { get; set; }
    public string? PauseReason { get; set; }
    // The mode the run was started with, kept to its end (2 Dec 2026): STOCK (stock only, every run before that day) or
    // STOCK_PRICE (stock with the price in force).
    public string PriceMode { get; set; } = "STOCK";
    // Variants whose price this run holds back (stock-only lines): all of them when the scheduled price guard tripped (PRICE_GUARD);
    // on runs before 28 Dec 2026 also those never confirmed on the marketplace (FIRST_PRICE).
    public string? PriceHeldJson { get; set; }
    public int PriceHeldCount { get; set; }
    public string? PriceHeldReason { get; set; }
    // Time spent paused, so Kalan Süre counts only the time the run ran.
    public DateTimeOffset? PausedAt { get; set; }
    public int PausedSeconds { get; set; }
    // A rate-limit answer during the run halved its pace for the rest of it.
    public bool PaceHalved { get; set; }
    // Offers the run never sent (a batch that failed): Eksik Bitti with their count; Eksikleri Gönder sends exactly these in
    // a new run (RecoveryRunId).
    public string? MissingJson { get; set; }
    public int MissingCount { get; set; }
    public Guid? RecoveryRunId { get; set; }
    // Variants the composer legitimately left out at build or send time (its own reasons): never missing. Null: a run of
    // the version before this was tracked, whose skipped count also held failed batches.
    public string? ExcludedJson { get; set; }
    // Nightly "read, compare, send the differences, prove" (plan of 2 Dec 2026, §5.1): the run's mode
    // (FullStockReconcileModes; FULL unless it was started as SHADOW or DIFF), kept to its end. Phase (null: a FULL run, or one from
    // before) is READ, SEND, VERIFY_WAIT, VERIFY or DONE; the comparison runs it read and proved with; the counts of its
    // read and proof (null: not computed); OutcomeJson: outcome code to count; WouldSendCount: what a DIFF run would send
    // (SHADOW).
    public string Mode { get; set; } = "FULL";
    public string? Phase { get; set; }
    public DateTimeOffset? PhaseChangedAt { get; set; }
    public Guid? ReadComparisonRunId { get; set; }
    public Guid? VerifyComparisonRunId { get; set; }
    public int VerifyAttempts { get; set; }
    public DateTimeOffset? VerifyDueAt { get; set; }
    public string? FallbackReason { get; set; }
    public int? ListingsRead { get; set; }
    public int? SameCount { get; set; }
    public int? DiffCount { get; set; }
    public int? DiffStockCount { get; set; }
    public int? DiffPriceCount { get; set; }
    public int? UnreadableSentCount { get; set; }
    public int? UnreadableNotSendableCount { get; set; }
    public int? ClosedCount { get; set; }
    public int? OpenDiffCount { get; set; }
    public int? HeldPriceDiffCount { get; set; }
    public int? NotProvenCount { get; set; }
    public string? OutcomeJson { get; set; }
    public int? WouldSendCount { get; set; }
    // Hourly checking (plan of 5 Dec 2026, S1): Cycle is HOURLY for a run a sub-daily schedule started outside its deep slot
    // (null: the day's deep run, or any run before); Breaker the K7 code of an hourly cycle that sent nothing (its reason in
    // words in PauseReason).
    public string? Cycle { get; set; }
    public string? Breaker { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public long Version { get; set; } = 1;
}

// One line of a nightly run (plan of 2 Dec 2026, §5.4): a variant whose read found a difference or could not be read, with
// what the read saw, what was sent and what the proof read found (Outcome, §4.3). Values are copied, so a purged comparison
// leaves the line whole; linked to its run by RunId (no foreign key, as the runs' other records). Operational data, kept 30
// days. Written by the SHADOW and DIFF runs (FullStockReconcileNightly).
public sealed class FullStockReconcileLine
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid VariantId { get; set; }
    public Guid? OfferId { get; set; }
    // PTT AVM: the product code the line was sent under.
    public string? Unit { get; set; }
    // The fields that differ, wrapped in commas (",STOCK,SALE_PRICE,").
    public string? DiffFields { get; set; }
    public string? ReadOutcome { get; set; }
    public decimal? PanelStockAtRead { get; set; }
    public decimal? MarketStockAtRead { get; set; }
    public decimal? PanelSaleAtRead { get; set; }
    public decimal? MarketSaleAtRead { get; set; }
    public decimal? PanelListAtRead { get; set; }
    public decimal? MarketListAtRead { get; set; }
    public long? ProjectionVersionAtRead { get; set; }
    public long? PriceVersionAtRead { get; set; }
    public Guid? SendJobId { get; set; }
    public string? SendResult { get; set; }
    public string? SendErrorCode { get; set; }
    public decimal? SentQuantity { get; set; }
    public decimal? SentSalePrice { get; set; }
    public decimal? SentListPrice { get; set; }
    public string? PriceHeldReason { get; set; }
    public decimal? VerifyStock { get; set; }
    public decimal? VerifySale { get; set; }
    public decimal? VerifyList { get; set; }
    public int? VerifyAttempt { get; set; }
    public string? Outcome { get; set; }
    public string? OutcomeNote { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

// The connection's "Stok ve Fiyat Kontrolü" schedule: OFF (no row is OFF too), DAILY or WEEKLY at Hour (Istanbul), on
// DayOfWeek (0 Sunday) for WEEKLY, or every 1, 2 or 4 hours (HOURLY, EVERY_2_HOURS, EVERY_4_HOURS) at Minute, the slot at
// Hour being the day's deep run. Configuration: a reset keeps it.
public sealed class FullStockReconcileSchedule : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string Frequency { get; set; }
    public int Hour { get; set; }
    public int Minute { get; set; }
    public int DayOfWeek { get; set; }
    public DateTimeOffset? LastStartedAt { get; set; }
    // Why the last due slot started nothing; null after a slot that started a run.
    public DateTimeOffset? LastSkippedAt { get; set; }
    public string? LastSkipReason { get; set; }
    // How the nightly run of this connection works (FullStockReconcileModes: FULL, SHADOW, DIFF; plan of 2 Dec 2026, §5.2).
    // Configuration, kept by a reset. Every row is FULL until the nightly diff phases switch a connection.
    public string Mode { get; set; } = "FULL";
    // The hourly cycles' own method of a sub-daily schedule (SHADOW or DIFF, plan of 5 Dec 2026, S1); the deep run keeps Mode.
    // Null while the frequency is not sub-daily. Configuration, kept by a reset.
    public string? CycleMode { get; set; }
    // The frequency and hourly method of a closed (OFF) schedule before it was closed (L48-01): switching the control on again
    // brings them back, in any browser. Null while it is on, and on one closed before 25 Dec 2026.
    public string? ClosedFrequency { get; set; }
    public string? ClosedCycleMode { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}
