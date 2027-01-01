using RC.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection
{
    public static class DiagnosticsServiceCollectionExtensions
    {
        /// <summary>
        /// Registers diagnostics with options from configuration, usually <c>builder.Configuration.GetSection("Diagnostics")</c>.
        /// </summary>
        public static IServiceCollection AddDiagnostics(this IServiceCollection services, IConfiguration section)
        {
            services.Configure<DiagnosticsOptions>(section);
            return services.AddDiagnostics();
        }

        /// <summary>Registers diagnostics, with options optionally set in code.</summary>
        public static IServiceCollection AddDiagnostics(
            this IServiceCollection services, Action<DiagnosticsOptions>? configure = null)
        {
            if (configure is not null) services.Configure(configure);
            services.AddOptions<DiagnosticsOptions>()
                .Validate(o => o.EndpointPath.StartsWith('/') && o.EndpointPath.Length > 1 && !o.EndpointPath.EndsWith('/'),
                    "EndpointPath must start with / and not end with /.")
                .Validate(o => o.MaxHeaderLength >= 2 && o.MaxSpansPerRequest > 0 && o.MaxStoredRequests > 0,
                    "The diagnostics limits must be positive.");
            services.TryAddSingleton<DiagnosticsCollector>();
            services.TryAddSingleton<ResultStore>();
            return services;
        }
    }
}

namespace Microsoft.AspNetCore.Builder
{
    public static class DiagnosticsApplicationBuilderExtensions
    {
        /// <summary>
        /// Captures each request that asks for diagnostics. Add it first, so that it times the whole pipeline.
        /// Does nothing unless <see cref="DiagnosticsOptions.Enabled"/> is set.
        /// </summary>
        public static IApplicationBuilder UseDiagnostics(this IApplicationBuilder app)
        {
            var services = app.ApplicationServices;
            var options = services.GetRequiredService<IOptions<DiagnosticsOptions>>().Value;
            if (!options.Enabled) return app;

            if (string.IsNullOrEmpty(options.AccessKey) && !services.GetRequiredService<IHostEnvironment>().IsDevelopment())
            {
                services.GetRequiredService<ILoggerFactory>().CreateLogger("RC.Diagnostics").LogWarning(
                    "Diagnostics are enabled but stay off, because this isn't the Development environment and no AccessKey is set.");
                return app;
            }
            return app.UseMiddleware<DiagnosticsMiddleware>();
        }
    }
}
