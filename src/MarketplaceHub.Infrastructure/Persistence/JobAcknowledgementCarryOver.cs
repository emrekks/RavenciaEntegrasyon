namespace MarketplaceHub.Infrastructure.Persistence;

// The one-off carry-over of the IntegrationJobAcknowledgements migration (1 Dec 2026): the dashboard's flow marks of the
// day before (integration.failure_acknowledgements: a connection's flow seen up to a time; one row on live at release)
// become marks of the failed jobs they covered, so nothing the owner marked turns red again.
// A job is marked when it belongs to the mark's tenant and connection, its type is one of the mark's flow
// (DashboardIntegrationMatrix.Kinds when the migration runs), it is failed (dead, awaiting review or blocked) and it
// ended at or before the time the mark covered. The newest mark wins where flows share a job type; a job already marked
// is left as it is. One set-based statement inside the migration's transaction: it writes only the new table and reads
// the old one and integration.jobs (no lock beyond a read on them).
public static class JobAcknowledgementCarryOver
{
    public static string Sql()
    {
        var flows = string.Join(", ", DashboardIntegrationMatrix.Kinds.SelectMany(kind => kind.JobTypes.Distinct().Select(type => $"('{kind.Key}', '{type}')")));
        return $"""
            INSERT INTO integration.job_acknowledgements ("Id", "TenantId", "JobId", "AcknowledgedByUserId", "AcknowledgedByName", "AcknowledgedAt")
            SELECT DISTINCT ON (job."Id") gen_random_uuid(), job."TenantId", job."Id", mark."AcknowledgedByUserId", mark."AcknowledgedByName", mark."AcknowledgedAt"
            FROM integration.failure_acknowledgements mark
            JOIN (VALUES {flows}) AS flow(key, job_type) ON flow.key = mark."Flow"
            JOIN integration.jobs job ON job."TenantId" = mark."TenantId" AND job."ConnectionId" = mark."ConnectionId" AND job."JobType" = flow.job_type
            WHERE job."Status" IN ('DEAD', 'MANUAL_REVIEW', 'BLOCKED') AND coalesce(job."CompletedAt", job."CreatedAt") <= mark."AcknowledgedUpTo"
            ORDER BY job."Id", mark."AcknowledgedAt" DESC
            ON CONFLICT ("JobId") DO NOTHING;
            """;
    }
}
