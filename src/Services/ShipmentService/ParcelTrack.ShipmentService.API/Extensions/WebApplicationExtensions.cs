using Microsoft.EntityFrameworkCore;
using ParcelTrack.ShipmentService.API.Middleware;
using ParcelTrack.ShipmentService.Infrastructure.Persistence;

namespace ParcelTrack.ShipmentService.API.Extensions;

public static class WebApplicationExtensions
{
    /// <summary>
    /// Applies pending migrations, then configures the middleware pipeline.
    /// Returns a Task because MigrateAsync is async — called directly from Program.cs
    /// to keep the top-level statements clean.
    /// </summary>
    public static async Task UseApiPipelineAsync(this WebApplication app)
    {
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ShipmentDbContext>().Database.MigrateAsync();
        }

        app.UseMiddleware<ExceptionHandlingMiddleware>();

        if (app.Environment.IsDevelopment())
        {
            app.MapApiDocumentation();
        }

        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapHealthChecks("/health");
    }
}
