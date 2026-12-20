using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace NVKDrive.Api.IntegrationTests;

public sealed class BookingApiFixture : IAsyncLifetime
{
    private const string Issuer = "nvkdrive-tests";
    private const string User = "nvkdrive";
    private const string Password = "nvkdrive-dev";
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(90);
    internal static readonly string Root = FindRoot();

    private readonly string project = $"nvkdrive-tests-{Guid.NewGuid():N}";
    private readonly SymmetricSecurityKey jwtKey = new(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray());
    private Process? api;
    private int port;
    private bool composeStarted;

    internal ConcurrentQueue<string> Log { get; } = new();
    internal ConcurrentQueue<string> RawLog { get; } = new();

    internal HttpClient Client { get; } = new() { Timeout = TimeSpan.FromSeconds(25) };

    public async Task InitializeAsync()
    {
        composeStarted = true;
        try
        {
            await ComposeAsync("up", "-d", "--wait", "--wait-timeout", "60", "postgres");
            string address = await ComposeAsync("port", "postgres", "5432");
            port = int.Parse(address.Trim().Split(':')[^1]);
            await using var admin = await OpenAsync(new NpgsqlConnection(ConnectionString("postgres")));
            await using var command = new NpgsqlCommand("CREATE DATABASE integration", admin);
            await command.ExecuteNonQueryAsync();
            await StartApiAsync();
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    internal Task<NpgsqlConnection> OpenAsync()
    {
        var connection = new NpgsqlConnection(ConnectionString("integration"));
        return OpenAsync(connection);
    }

    private static async Task<NpgsqlConnection> OpenAsync(NpgsqlConnection connection)
    {
        try
        {
            await connection.OpenAsync();
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    internal string Token(Guid userId)
    {
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Issuer,
            Claims = new Dictionary<string, object> { [JwtRegisteredClaimNames.Sub] = userId.ToString() },
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Convert.ToHexString(jwtKey.Key))),
                SecurityAlgorithms.HmacSha256),
        };
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    internal async Task RestartAsync()
    {
        await StopApiAsync();
        await StartApiAsync();
    }

    public async Task DisposeAsync()
    {
        await StopApiAsync();
        Client.Dispose();
        if (composeStarted)
        {
            composeStarted = false;
            await ComposeAsync("down", "-v");
        }
    }

    private async Task StartApiAsync()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var dll = Path.Combine(Root, "src", "NVKDrive.Api", "bin", configuration, "net10.0", "NVKDrive.Api.dll");
        var info = Command("dotnet", dll);
        info.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        info.Environment["ConnectionStrings__Bookings"] = ConnectionString("integration");
        info.Environment["Bookings__SeedDemoTrip"] = "false";
        info.Environment["Jwt__SigningKey"] = Convert.ToHexString(jwtKey.Key);
        info.Environment["Jwt__Issuer"] = Issuer;
        info.Environment["Jwt__Audience"] = Issuer;
        info.Environment["Logging__LogLevel__Microsoft"] = "Warning";
        info.Environment["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information";

        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        Log.Clear();
        RawLog.Clear();
        api = new Process { StartInfo = info, EnableRaisingEvents = true };
        api.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not { } line)
                return;
            RawLog.Enqueue(line);
            if (!line.StartsWith('{'))
                return;

            try
            {
                using var json = JsonDocument.Parse(line);
                var entry = json.RootElement;
                if (!entry.TryGetProperty("EventId", out var eventId) || eventId.ValueKind != JsonValueKind.Number)
                    return;

                Log.Enqueue(line);
                const string listening = "Now listening on: ";
                if (entry.TryGetProperty("Message", out var message) && message.ValueKind == JsonValueKind.String
                    && message.GetString() is { } value && value.StartsWith(listening, StringComparison.Ordinal)
                    && Uri.TryCreate(value[listening.Length..], UriKind.Absolute, out var address))
                    ready.TrySetResult(address);
            }
            catch (JsonException)
            {
                // Raw output remains available for diagnostics and secret checks.
            }
        };
        api.ErrorDataReceived += (_, args) => { if (args.Data is not null) RawLog.Enqueue(args.Data); };
        api.Exited += (_, _) => ready.TrySetException(new InvalidOperationException("The API exited during startup."));
        api.Start();
        api.BeginOutputReadLine();
        api.BeginErrorReadLine();
        try
        {
            Address = await ready.Task.WaitAsync(StartupTimeout);
        }
        catch (Exception error)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, RawLog), error);
        }
    }

    internal Uri Address { get; private set; } = null!;

    private async Task StopApiAsync()
    {
        if (api is null)
            return;

        if (!api.HasExited)
        {
            api.Kill(entireProcessTree: true);
            await api.WaitForExitAsync();
        }
        api.Dispose();
        api = null;
    }

    private async Task<string> ComposeAsync(params string[] args)
    {
        var info = Command("docker", ["compose", "-p", project, .. args]);
        info.Environment["NVKDRIVE_POSTGRES_PORT"] = "0";
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Docker Compose.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{await output}{await error}");
        return await output;
    }

    private string ConnectionString(string database) => new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1", Port = port, Database = database, Username = User, Password = Password,
        ApplicationName = "nvkdrive-http-tests", Timeout = 5, Pooling = false,
        SslMode = SslMode.Disable,
    }.ConnectionString;

    private static ProcessStartInfo Command(string executable, params string[] args)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (string argument in args)
            info.ArgumentList.Add(argument);
        return info;
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "NVKDrive.sln")))
                return directory.FullName;
        throw new DirectoryNotFoundException("NVKDrive.sln");
    }
}
