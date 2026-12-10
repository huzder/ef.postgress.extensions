using ef.postgress.extensions.Generation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

namespace ef.postgress.extensions;

/// <summary>Registers the PostgreSQL LINQ extensions in EF's service provider.</summary>
public static class PostgresExtensionsOptions
{
    public static DbContextOptionsBuilder UsePostgresExtensions(this DbContextOptionsBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var infrastructure = (IDbContextOptionsBuilderInfrastructure)builder;
        if (builder.Options.FindExtension<PostgresExtensionsOptionsExtension>() is null)
            infrastructure.AddOrUpdateExtension(new PostgresExtensionsOptionsExtension());
        return builder;
    }

    public static DbContextOptionsBuilder<TContext> UsePostgresExtensions<TContext>(
        this DbContextOptionsBuilder<TContext> builder) where TContext : DbContext
    {
        UsePostgresExtensions((DbContextOptionsBuilder)builder);
        return builder;
    }

    /// <summary>Enables the extension directly in the UseNpgsql callback.</summary>
    public static NpgsqlDbContextOptionsBuilder UsePostgresExtensions(
        this NpgsqlDbContextOptionsBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ((IRelationalDbContextOptionsBuilderInfrastructure)builder).OptionsBuilder.UsePostgresExtensions();
        return builder;
    }

    /// <summary>
    /// For an explicitly supplied EF internal IServiceProvider only. Normal AddDbContext
    /// users should use UsePostgresExtensions on their options instead.
    /// </summary>
    public static IServiceCollection AddEntityFrameworkPostgresExtensions(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddEntityFrameworkNpgsql();
        PostgresExtensionsOptionsExtension.RegisterServices(services);
        return services;
    }
}

internal sealed class PostgresExtensionsOptionsExtension : IDbContextOptionsExtension
{
    public PostgresExtensionsOptionsExtension() => Info = new ExtensionInfo(this);

    public DbContextOptionsExtensionInfo Info { get; }

    public void ApplyServices(IServiceCollection services) => RegisterServices(services);

    internal static void RegisterServices(IServiceCollection services)
    {
        // EF/Npgsql use TryAdd for this singleton. The extension works whether its
        // ApplyServices runs before or after the Npgsql provider's ApplyServices.
        var existing = services.Where(d => d.ServiceType == typeof(IQuerySqlGeneratorFactory)).ToArray();
        if (existing.Any(d => d.ImplementationType != typeof(NpgsqlQuerySqlGeneratorFactory)
                           && d.ImplementationType != typeof(PostgresQuerySqlGeneratorFactory)))
            throw new InvalidOperationException(
                "PostgresExtensions cannot replace a custom IQuerySqlGeneratorFactory. Configure a compatible factory explicitly.");

        foreach (var descriptor in existing)
            services.Remove(descriptor);
        services.AddSingleton<IQuerySqlGeneratorFactory, PostgresQuerySqlGeneratorFactory>();
    }

    public void Validate(IDbContextOptions options)
    {
        if (options.FindExtension<NpgsqlOptionsExtension>() is null)
            throw new InvalidOperationException("UsePostgresExtensions requires the Npgsql EF Core provider. Call UseNpgsql.");

        // EF skips ApplyServices for an externally supplied internal service provider.
        var provider = options.FindExtension<CoreOptionsExtension>()?.InternalServiceProvider;
        if (provider is not null &&
            provider.GetService<IQuerySqlGeneratorFactory>() is not PostgresQuerySqlGeneratorFactory)
            throw new InvalidOperationException(
                "The supplied EF internal service provider is missing PostgresExtensions. Call AddEntityFrameworkPostgresExtensions before building it.");
    }

    private sealed class ExtensionInfo(PostgresExtensionsOptionsExtension extension)
        : DbContextOptionsExtensionInfo(extension)
    {
        public override bool IsDatabaseProvider => false;
        public override string LogFragment => "PostgresExtensions ";
        public override int GetServiceProviderHashCode() => 0;
        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other)
            => other is ExtensionInfo;
        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo)
            => debugInfo["PostgresExtensions:Enabled"] = "1";
    }
}
