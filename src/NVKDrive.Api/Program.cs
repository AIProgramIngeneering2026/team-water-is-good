using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using NVKDrive.Api;
using NVKDrive.Application.Bookings;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.IncludeScopes = true;
    options.UseUtcTimestamp = true;
    options.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
});
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);
builder.Services.AddBookingPersistence(builder.Configuration);
builder.Services.AddHealthChecks()
    .AddCheck<PostgresReadinessCheck>("postgres", timeout: TimeSpan.FromSeconds(3));
builder.Services.AddGeocoding(builder.Configuration);
builder.Services.AddSingleton<IBookingJobResponseFactory, BookingJobResponseFactory>();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.MapInboundClaims = false;
    options.IncludeErrorDetails = false;
    var signingKey = builder.Configuration["Jwt:SigningKey"];
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidIssuer = builder.Configuration["Jwt:Issuer"],
        ValidAudience = builder.Configuration["Jwt:Audience"],
        IssuerSigningKey = string.IsNullOrEmpty(signingKey)
            ? null
            : new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateIssuerSigningKey = true,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.Zero
    };
});
builder.Services.AddAuthorizationBuilder().AddPolicy(JobEndpoints.CallerPolicy, policy =>
    policy.RequireAuthenticatedUser().RequireAssertion(context =>
        JobEndpoints.TryGetCallerId(context.User, out _)));

var app = builder.Build();
await using (var scope = app.Services.CreateAsyncScope())
{
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<NVKDrive.Infrastructure.Storage.Postgres.BookingDbContext>>();
    await using var database = await factory.CreateDbContextAsync();
    await database.Database.MigrateAsync();
}
app.Use(async (context, next) =>
{
    var correlationId = Guid.NewGuid().ToString("N");
    context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Correlation-ID"] = correlationId;
        return Task.CompletedTask;
    });
    using var scope = app.Logger.BeginScope(new Dictionary<string, object>
    {
        ["correlation_id"] = correlationId
    });
    await next(context);
});
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        throw;
    }
    catch (BadHttpRequestException exception) when (!context.Response.HasStarted && exception.StatusCode is 400 or 413)
    {
        context.Response.Clear();
        var response = exception.StatusCode == 413
            ? ApiResponses.PayloadTooLarge()
            : ApiResponses.ValidationError("The request is invalid.");
        await response.ExecuteAsync(context);
    }
    catch (Exception) when (!context.Response.HasStarted)
    {
        app.Logger.LogError("The request could not be completed. {error_code}", "INTERNAL_ERROR");
        context.Response.Clear();
        await ApiResponses.InternalError().ExecuteAsync(context);
    }
});
app.UseStatusCodePages(async statusContext =>
{
    var context = statusContext.HttpContext;
    var status = context.Response.StatusCode;
    var response = status switch
    {
        400 => ApiResponses.ValidationError("The request is invalid."),
        401 or 403 => ApiResponses.Unauthorized(),
        404 => ApiResponses.Error(404, "NOT_FOUND", "The route was not found."),
        405 => ApiResponses.Error(405, "METHOD_NOT_ALLOWED", "The method is not supported by this route."),
        413 => ApiResponses.PayloadTooLarge(),
        _ => ApiResponses.InternalError()
    };
    if (status is 401 or 403)
        context.Response.Headers.WWWAuthenticate = "Bearer";
    await response.ExecuteAsync(context);
});
app.UseAuthentication();
app.UseAuthorization();
app.MapBookingJobs();
app.MapGeocoding();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready");
app.Run();

public partial class Program { }
