using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace ParcelTrack.ShipmentService.API.Extensions;

public static class AuthenticationExtensions
{
    public static IServiceCollection AddKeycloakAuthentication(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.Authority = configuration["Keycloak:Authority"];
                options.Audience = configuration["Keycloak:Audience"];
                // Authority is the public URL and must equal the token's issuer. In Docker that URL is not
                // reachable from inside the network, so MetadataAddress can point at the internal one.
                var metadataAddress = configuration["Keycloak:MetadataAddress"];
                if (!string.IsNullOrWhiteSpace(metadataAddress))
                    options.MetadataAddress = metadataAddress;
                options.TokenValidationParameters.ValidIssuer = configuration["Keycloak:Authority"];
                options.RequireHttpsMetadata = configuration.GetValue("Keycloak:RequireHttpsMetadata", !environment.IsDevelopment());
                options.TokenValidationParameters.ValidateIssuer = true;
                options.TokenValidationParameters.ValidateAudience = true;
                options.TokenValidationParameters.ValidateLifetime = true;
            });

        services.AddAuthorization();

        return services;
    }
}