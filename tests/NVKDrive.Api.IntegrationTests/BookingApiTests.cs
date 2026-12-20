using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit.Abstractions;

namespace NVKDrive.Api.IntegrationTests;

public sealed class BookingApiTests(BookingApiFixture fixture, ITestOutputHelper output) : IClassFixture<BookingApiFixture>, IAsyncLifetime
{
    private static readonly OpenApiContract Contract = new();
    private readonly Guid owner = Guid.NewGuid();
    private readonly Guid trip = Guid.NewGuid();

    public async Task InitializeAsync() => await SetSeatsAsync(4);
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Health_endpoints_are_ready_with_postgres_without_authentication()
    {
        using var live = await fixture.Client.GetAsync(new Uri(fixture.Address, "/health/live"));
        using var ready = await fixture.Client.GetAsync(new Uri(fixture.Address, "/health/ready"));
        Assert.Equal(System.Net.HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, ready.StatusCode);
    }

    [Fact]
    public async Task Creation_and_result_survive_restart()
    {
        Assert.Equal(1, await ScalarAsync("""
            SELECT count(*)::int FROM "__EFMigrationsHistory"
            WHERE "MigrationId" = '20261129182214_InitialBookingSchema'
            """));
        var key = Guid.NewGuid();
        var initial = await PostAsync(key);
        var job = Expect(initial, 201);
        Assert.Equal("CONFIRMED", job.GetProperty("status").GetString());
        var id = JobId(job);
        Assert.Equal(201, initial.Status);
        Assert.Equal(initial.Body, (await GetAsync(id)).Body);
        await fixture.RestartAsync();
        Assert.Equal(initial, await PostAsync(key));
        var read = await GetAsync(id);
        Expect(read, 200);
        Assert.Equal(initial.Body, read.Body);
    }

    [Fact]
    public async Task Requires_jwt_and_hides_other_owners_jobs()
    {
        Expect(await PostAsync(Guid.NewGuid(), anonymous: true), 401, "UNAUTHORIZED");
        Expect(await GetAsync(Guid.NewGuid(), anonymous: true), 401, "UNAUTHORIZED");
        var id = JobId(Expect(await PostAsync(Guid.NewGuid()), 201));
        var outsider = Guid.NewGuid();
        var missing = await GetAsync(Guid.NewGuid(), caller: outsider);
        Expect(missing, 404, "JOB_NOT_FOUND");
        Assert.Equal(missing, await GetAsync(id, caller: outsider));
    }

    [Fact]
    public async Task Rejects_status_and_invalid_seats_without_reserving_key()
    {
        var key = Guid.NewGuid();
        Expect(await PostAsync(key, submittedStatus: "CONFIRMED"), 400, "VALIDATION_ERROR");
        Expect(await PostAsync(key, seats: 0), 400, "INVALID_SEAT_COUNT");
        Expect(await PostAsync(key, seats: -1), 400, "INVALID_SEAT_COUNT");
        await AssertCountsAsync(0, 0, 4);
        Expect(await PostAsync(key), 201);
    }

    [Fact]
    public async Task Same_key_replays_one_booking_and_changed_body_conflicts()
    {
        var key = Guid.NewGuid();
        var initial = await PostAsync(key);
        var id = JobId(Expect(initial, 201));
        Assert.Equal(initial, await PostAsync(key));
        await AssertCountsAsync(1, 1, 3);
        Expect(await PostAsync(key, seats: 2), 409, "IDEMPOTENCY_KEY_REUSED");
        await AssertCountsAsync(1, 1, 3);
        Assert.NotEqual(id, JobId(Expect(await PostAsync(key, caller: Guid.NewGuid()), 201)));
        await AssertCountsAsync(2, 2, 2);
        Assert.Equal(3, Expect(await GetAsync(id), 200).GetProperty("result").GetProperty("remainingSeats").GetInt32());
    }

    [Fact]
    public async Task test_create_job_with_concurrent_identical_requests_books_once()
    {
        var key = Guid.NewGuid();

        var responses = await Task.WhenAll(PostAsync(key), PostAsync(key));

        var completed = responses.First(response => response.Status == 201);
        var id = JobId(Expect(completed, 201));
        Assert.All(responses, response =>
        {
            if (response.Status == 201)
                Assert.Equal(completed, response);
            else
                Assert.Equal(id, Expect(response, 409, "JOB_IN_PROGRESS").GetProperty("details").GetProperty("jobId").GetGuid());
        });
        Assert.Equal(completed, await PostAsync(key));
        var read = Expect(await GetAsync(id), 200);
        Assert.Equal("CONFIRMED", read.GetProperty("status").GetString());
        Assert.Equal(3, read.GetProperty("result").GetProperty("remainingSeats").GetInt32());
        await AssertCountsAsync(1, 1, 3);
    }

    [Fact]
    public async Task Created_can_resume_and_expired_processing_persists_failure()
    {
        var (created, createdKey) = await SeedJobAsync(processing: false);
        Assert.Equal(created, JobId(Expect(await PostAsync(createdKey), 201)));
        var (pending, pendingKey) = await SeedJobAsync(processing: true);
        var progress = Expect(await PostAsync(pendingKey), 409, "JOB_IN_PROGRESS");
        Assert.Equal(pending, progress.GetProperty("details").GetProperty("jobId").GetGuid());
        Expect(await PostAsync(pendingKey, seats: 2), 409, "IDEMPOTENCY_KEY_REUSED");
        await ExecuteAsync("""
            UPDATE booking_jobs SET "LeaseExpiresAt" = now() - interval '1 second' WHERE "Id" = @job
            """, ("job", pending));
        await AssertFailedAsync(pending, "PROCESSING_INTERRUPTED");
        var expired = await PostAsync(pendingKey);
        Expect(expired, 500, "PROCESSING_INTERRUPTED");
        Assert.Equal(expired, await PostAsync(pendingKey));
        await AssertCountsAsync(2, 1, 3);
    }

    [Fact]
    public async Task Business_failure_is_replayed_after_a_seat_becomes_available()
    {
        await SetSeatsAsync(0);
        var key = Guid.NewGuid();
        var rejected = await PostAsync(key);
        var body = Expect(rejected, 409, "INSUFFICIENT_SEATS");
        var id = body.GetProperty("details").GetProperty("jobId").GetGuid();
        await SetSeatsAsync(1);
        Assert.Equal(rejected, await PostAsync(key));
        await AssertFailedAsync(id, "INSUFFICIENT_SEATS");
        await AssertCountsAsync(1, 0, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Booking_events_connect_creation_and_status_without_logging_secrets(bool succeeds)
    {
        if (!succeeds)
            await SetSeatsAsync(0);

        var secret = $"synthetic-secret-{Guid.NewGuid():N}";
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(fixture.Address, "/jobs"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Token(owner));
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Headers.Add("X-Correlation-ID", secret);
        request.Content = JsonContent.Create(new
        {
            operation = "CREATE_BOOKING", tripId = trip, seatCount = 1, bookingForOthers = false
        });

        using var creation = await fixture.Client.SendAsync(request);
        var body = Expect(new Response((int)creation.StatusCode, await creation.Content.ReadAsStringAsync()),
            succeeds ? 201 : 409, succeeds ? null : "INSUFFICIENT_SEATS");
        var id = succeeds ? JobId(body) : body.GetProperty("details").GetProperty("jobId").GetGuid();
        var creationId = Assert.Single(creation.Headers.GetValues("X-Correlation-ID"));

        using var lookup = new HttpRequestMessage(HttpMethod.Get, new Uri(fixture.Address, $"/jobs/{id}"));
        lookup.Headers.Authorization = request.Headers.Authorization;
        using var status = await fixture.Client.SendAsync(lookup);
        status.EnsureSuccessStatusCode();
        var lookupId = Assert.Single(status.Headers.GetValues("X-Correlation-ID"));
        Assert.NotEqual(creationId, lookupId);
        Assert.NotEqual(secret, creationId);

        var invalid = await SendAsync(HttpMethod.Post, "/jobs", "/jobs", owner,
            new { operation = "CREATE_BOOKING", @private = secret }, Guid.NewGuid());
        Assert.Equal(400, invalid.Status);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        JsonElement[] events;
        do
        {
            events = fixture.Log.Select(line =>
            {
                using var json = JsonDocument.Parse(line);
                return json.RootElement.Clone();
            }).Where(entry => entry.TryGetProperty("State", out var state)
                && state.TryGetProperty("job_id", out var job) && job.GetGuid() == id).ToArray();
            if (events.Length < 3)
                await Task.Delay(20, wait.Token);
        } while (events.Length < 3);

        Assert.Collection(events,
            entry => CheckEvent(entry, 7101, "Information", creationId, "CREATE_BOOKING", "Started"),
            entry =>
            {
                CheckEvent(entry, 7102, succeeds ? "Information" : "Warning", creationId,
                    "CREATE_BOOKING", succeeds ? "Confirmed" : "Failed");
                if (!succeeds)
                    Assert.Equal("INSUFFICIENT_SEATS", entry.GetProperty("State").GetProperty("error_code").GetString());
            },
            entry => CheckEvent(entry, 7103, "Information", lookupId, "GET_JOB", succeeds ? "Confirmed" : "Failed"));
        Assert.DoesNotContain(fixture.RawLog, line => line.Contains(secret, StringComparison.Ordinal)
            || line.Contains(request.Headers.Authorization!.Parameter!, StringComparison.Ordinal));
    }

    private static void CheckEvent(JsonElement entry, int id, string level, string correlationId,
        string operation, string outcome)
    {
        Assert.Equal(id, entry.GetProperty("EventId").GetInt32());
        Assert.Equal(level, entry.GetProperty("LogLevel").GetString());
        Assert.True(entry.GetProperty("Timestamp").TryGetDateTimeOffset(out _));
        Assert.Contains(entry.GetProperty("Scopes").EnumerateArray(),
            scope => scope.TryGetProperty("correlation_id", out var value) && value.GetString() == correlationId);
        var state = entry.GetProperty("State");
        Assert.Equal(operation, state.GetProperty("operation").GetString());
        Assert.Equal(outcome, state.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task Failed_commit_rolls_back_booking_result_and_response()
    {
        // The deferred trigger raises at commit, once all UPDATE and INSERT statements ran.
        await ExecuteAsync($"""
            CREATE FUNCTION reject_test_commit() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF EXISTS (SELECT 1 FROM booking_jobs WHERE "Id" = NEW."JobId" AND "TripId" = '{trip}') THEN
                    RAISE EXCEPTION 'nvkdrive injected commit failure';
                END IF;
                RETURN NEW;
            END;
            $$;
            CREATE CONSTRAINT TRIGGER reject_test_commit AFTER UPDATE ON idempotency_requests
            DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW WHEN (NEW."ResponseStatus" = 201) EXECUTE FUNCTION reject_test_commit();
            """);
        try
        {
            var key = Guid.NewGuid();
            var failure = Expect(await PostAsync(key), 500, "INTERNAL_ERROR");
            Assert.Equal(2, failure.EnumerateObject().Count());
            Assert.Equal("The request could not be completed.", failure.GetProperty("message").GetString());
            Assert.Equal(1, await ScalarAsync("""
                SELECT count(*)::int FROM booking_jobs j
                JOIN idempotency_requests r ON j."Id" = r."JobId"
                WHERE r."Key" = @key AND j."Status" = 1 AND j."ResultJson" IS NULL
                    AND r."ResponseStatus" IS NULL AND r."ResponseBody" IS NULL
                """, ("key", key)));
            await AssertCountsAsync(1, 0, 4);

            await using var connection = await fixture.OpenAsync();
            await using var lookup = CreateCommand(connection,
                """SELECT "JobId" FROM idempotency_requests WHERE "UserId" = @owner AND "Key" = @key""",
                ("owner", owner), ("key", key));
            var jobId = Assert.IsType<Guid>(await lookup.ExecuteScalarAsync());
            await WriteFailedCommitEventsAsync(jobId);

            // Advance only this test job's lease to exercise recovery immediately.
            await ExecuteAsync("""
                UPDATE booking_jobs SET "LeaseExpiresAt" = now() - interval '1 second' WHERE "Id" = @job
                """, ("job", jobId));
            await AssertFailedAsync(jobId, "PROCESSING_INTERRUPTED");
            output.WriteLine($"job_id={jobId} status=FAILED error_code=PROCESSING_INTERRUPTED");
        }
        finally
        {
            await ExecuteAsync("DROP TRIGGER reject_test_commit ON idempotency_requests; DROP FUNCTION reject_test_commit()");
        }
    }

    private async Task WriteFailedCommitEventsAsync(Guid jobId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        var events = new Dictionary<int, (string? CorrelationId, JsonElement Log)>();
        while (events.Count < 2)
        {
            foreach (var line in fixture.Log.ToArray())
            {
                if (!line.StartsWith('{'))
                    continue;

                using var document = JsonDocument.Parse(line);
                var log = document.RootElement;
                var eventId = log.GetProperty("EventId").GetInt32();
                if (eventId is not (7101 or 7102))
                    continue;

                var state = log.GetProperty("State");
                if (state.GetProperty("job_id").GetGuid() != jobId)
                    continue;

                var correlationId = log.GetProperty("Scopes").EnumerateArray()
                    .Where(scope => scope.ValueKind == JsonValueKind.Object)
                    .Single(scope => scope.TryGetProperty("correlation_id", out _))
                    .GetProperty("correlation_id").GetString();
                events[eventId] = (correlationId, log.Clone());
            }

            if (events.Count < 2)
                await poll.WaitForNextTickAsync(timeout.Token);
        }

        Assert.False(string.IsNullOrWhiteSpace(events[7101].CorrelationId));
        Assert.Equal(events[7101].CorrelationId, events[7102].CorrelationId);
        Assert.Equal("Started", events[7101].Log.GetProperty("State").GetProperty("outcome").GetString());
        var completion = events[7102].Log.GetProperty("State");
        Assert.Equal("Interrupted", completion.GetProperty("outcome").GetString());
        Assert.Equal("EXECUTION_INTERRUPTED", completion.GetProperty("error_code").GetString());

        foreach (var eventId in new[] { 7101, 7102 })
        {
            var (correlationId, log) = events[eventId];
            var state = log.GetProperty("State");
            output.WriteLine(JsonSerializer.Serialize(new
            {
                timestamp = log.GetProperty("Timestamp").GetString(),
                level = log.GetProperty("LogLevel").GetString(),
                event_id = eventId,
                correlation_id = correlationId,
                job_id = jobId,
                operation = state.GetProperty("operation").GetString(),
                outcome = state.GetProperty("outcome").GetString(),
                error_code = state.TryGetProperty("error_code", out var error) ? error.GetString() : null,
            }));
        }
    }

    [Fact]
    public async Task Concurrent_jobs_compete_for_the_last_seat()
    {
        await SetSeatsAsync(1);
        await using var connection = await fixture.OpenAsync();
        await using var gate = await connection.BeginTransactionAsync();
        await using var command = CreateCommand(connection, """SELECT "Id" FROM trips WHERE "Id" = @trip FOR UPDATE""", ("trip", trip));
        command.Transaction = gate;
        await command.ExecuteScalarAsync();
        var first = PostAsync(Guid.NewGuid());
        var second = PostAsync(Guid.NewGuid());
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            while (await ScalarAsync("""
                SELECT count(*)::int FROM pg_stat_activity
                WHERE application_name = 'nvkdrive-http-tests' AND wait_event_type = 'Lock'
                    AND query LIKE 'SELECT %FROM trips%FOR UPDATE%'
                """) != 2)
                await poll.WaitForNextTickAsync(timeout.Token);
        }
        finally
        {
            await gate.CommitAsync();
        }
        var responses = await Task.WhenAll(first, second);
        Assert.Equal(new[] { 201, 409 }, responses.Select(response => response.Status).Order());
        Expect(responses.Single(response => response.Status == 409), 409, "INSUFFICIENT_SEATS");
        await AssertCountsAsync(2, 1, 0);
    }

    private async Task<(Guid Job, Guid Key)> SeedJobAsync(bool processing)
    {
        var job = Guid.NewGuid();
        var key = Guid.NewGuid();
        await ExecuteAsync("""
            INSERT INTO booking_jobs ("Id", "UserId", "TripId", "SeatCount", "BookingForOthers",
                "Status", "CreatedAt", "UpdatedAt", "LeaseWorkerId", "LeaseToken", "LeaseExpiresAt")
            VALUES (@job, @owner, @trip, 1, FALSE, @status, now(), now(),
                CASE WHEN @status = 1 THEN @worker END, CASE WHEN @status = 1 THEN 'test-lease' END,
                CASE WHEN @status = 1 THEN now() + interval '10 minutes' END);
            INSERT INTO idempotency_requests ("UserId", "Key", "JobId") VALUES (@owner, @key, @job);
            """, ("job", job), ("owner", owner), ("trip", trip), ("status", processing ? 1 : 0),
            ("worker", Guid.NewGuid()), ("key", key));
        return (job, key);
    }

    private Task<Response> PostAsync(Guid key, int seats = 1, Guid? caller = null, bool anonymous = false,
        string? submittedStatus = null)
    {
        var body = new Dictionary<string, object>
        {
            ["operation"] = "CREATE_BOOKING", ["tripId"] = trip, ["seatCount"] = seats, ["bookingForOthers"] = seats > 1,
        };
        if (submittedStatus is not null)
            body["status"] = submittedStatus;
        return SendAsync(HttpMethod.Post, "/jobs", "/jobs", anonymous ? null : caller ?? owner, body, key);
    }

    private Task<Response> GetAsync(Guid id, Guid? caller = null, bool anonymous = false) =>
        SendAsync(HttpMethod.Get, $"/jobs/{id}", "/jobs/{jobId}", anonymous ? null : caller ?? owner);

    private async Task<Response> SendAsync(HttpMethod method, string path, string route, Guid? caller,
        object? body = null, Guid? key = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(fixture.Address, path));
        if (caller is { } user)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Token(user));
        if (key is { } id)
            request.Headers.Add("Idempotency-Key", id.ToString());
        if (body is not null)
            request.Content = JsonContent.Create(body);
        using var response = await fixture.Client.SendAsync(request);
        var result = new Response((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        using var json = JsonDocument.Parse(result.Body);
        Contract.Validate(method.Method.ToLowerInvariant(), route, result.Status,
            response.Content.Headers.ContentType?.MediaType, json.RootElement);
        return result;
    }

    private static JsonElement Expect(Response response, int status, string? code = null)
    {
        Assert.True(response.Status == status, $"Expected {status} but got {response.Status}. Body: {response.Body}");
        using var json = JsonDocument.Parse(response.Body);
        if (code is not null)
            Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
        return json.RootElement.Clone();
    }

    private static Guid JobId(JsonElement job) => job.GetProperty("id").GetGuid();

    private async Task AssertFailedAsync(Guid id, string code)
    {
        var job = Expect(await GetAsync(id), 200);
        Assert.Equal("FAILED", job.GetProperty("status").GetString());
        Assert.Equal(code, job.GetProperty("error").GetProperty("code").GetString());
    }

    private Task SetSeatsAsync(int seats) => ExecuteAsync("""
        INSERT INTO trips ("Id", "DriverId", "RemainingSeats", "Status") VALUES (@trip, @driver, @seats, 0)
        ON CONFLICT ("Id") DO UPDATE SET "RemainingSeats" = EXCLUDED."RemainingSeats"
        """, ("trip", trip), ("driver", Guid.NewGuid()), ("seats", seats));

    private async Task AssertCountsAsync(int jobs, int bookings, int seats)
    {
        await using var connection = await fixture.OpenAsync();
        await using var command = CreateCommand(connection, """
            SELECT (SELECT count(*)::int FROM booking_jobs WHERE "TripId" = t."Id"),
                   (SELECT count(*)::int FROM bookings WHERE "TripId" = t."Id"), t."RemainingSeats"
            FROM trips t WHERE t."Id" = @trip
            """, ("trip", trip));
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((jobs, bookings, seats), (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)));
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await fixture.OpenAsync();
        await using var command = CreateCommand(connection, sql, parameters);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<int> ScalarAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await fixture.OpenAsync();
        await using var command = CreateCommand(connection, sql, parameters);
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static NpgsqlCommand CreateCommand(NpgsqlConnection connection, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }

    private sealed record Response(int Status, string Body);
}
