using NVKDrive.Domain.Bookings;

namespace NVKDrive.Core.Tests.Domain.Bookings;

public sealed class BookingJobLeaseTests
{
    [Theory]
    [InlineData(true, "token", 1, "INVALID_PARAMETER", "workerId")]
    [InlineData(false, " ", 1, "INVALID_PARAMETER", "leaseToken")]
    [InlineData(false, "token", 0, "JOB_LEASE_EXPIRED", "leaseToken")]
    public void test_start_with_invalid_lease_preserves_created_job(
        bool emptyWorker, string token, int validSeconds, string code, string field)
    {
        var now = DateTimeOffset.UnixEpoch;
        var job = new BookingJob(Guid.NewGuid());
        var lease = new JobLease(emptyWorker ? Guid.Empty : Guid.NewGuid(), token, now.AddSeconds(validSeconds));

        var error = job.Start(lease, now);

        Assert.NotNull(error);
        Assert.Equal(code, error.Code);
        Assert.Equal(field, error.Field);
        Assert.Equal(BookingJobStatus.Created, job.Status);
        Assert.Null(job.Lease);
        Assert.Null(job.Error);
    }
}
