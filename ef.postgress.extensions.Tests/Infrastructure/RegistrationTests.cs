using ef.postgress.extensions.Generation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.DependencyInjection;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Internal;

namespace ef.postgress.extensions.Tests.Infrastructure;

public class RegistrationTests
{
    private const string Connection = "Host=localhost;Database=draft;Username=draft;Password=draft";

    [Fact]
    public void AddDbContext_Registers_Extensions_In_Ef_Internal_Di()
    {
        var services = new ServiceCollection();
        services.AddDbContext<TestContext>(options =>
            options.UseNpgsql(Connection, pg => pg.UsePostgresExtensions()));

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestContext>();
        AssertEnabled(db);

        var query = db.Messages.AsCte().Select(m => m.Id);
        Assert.StartsWith("WITH ", query.ToQueryString());
    }

    [Fact]
    public void Typed_Options_Are_Idempotent_And_Independent_Of_Registration_Order()
    {
        var builder = new DbContextOptionsBuilder<TestContext>();
        Assert.Same(builder, builder.UsePostgresExtensions());
        builder.UseNpgsql(Connection).UsePostgresExtensions().UsePostgresExtensions();
        Assert.Single(builder.Options.Extensions, e => e.GetType().Name == "PostgresExtensionsOptionsExtension");

        using var db = new TestContext(builder.Options);
        AssertEnabled(db);
    }

    [Fact]
    public void Ordinary_Npgsql_Contexts_Are_Not_Affected()
    {
        using var enabled = new TestContext(new DbContextOptionsBuilder<TestContext>()
            .UseNpgsql(Connection).UsePostgresExtensions().Options);
        using var disabled = new TestContext(new DbContextOptionsBuilder<TestContext>()
            .UseNpgsql(Connection).Options);

        AssertEnabled(enabled);
        Assert.IsType<NpgsqlQuerySqlGeneratorFactory>(disabled.GetService<IQuerySqlGeneratorFactory>());
        var query = disabled.Messages.AsCte();
        Assert.Throws<InvalidOperationException>(() => query.ToQueryString());
    }

    [Fact]
    public void Factory_Registration_Works_With_AddDbContextFactory()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<TestContext>(options =>
            options.UseNpgsql(Connection).UsePostgresExtensions());
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<TestContext>>();
        using var db = factory.CreateDbContext();
        AssertEnabled(db);
    }

    [Fact]
    public void Pool_Registration_Works_With_AddDbContextPool()
    {
        var services = new ServiceCollection();
        services.AddDbContextPool<TestContext>(options =>
            options.UseNpgsql(Connection).UsePostgresExtensions());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        AssertEnabled(scope.ServiceProvider.GetRequiredService<TestContext>());
    }

    [Fact]
    public void Explicit_Internal_Service_Provider_Is_Supported()
    {
        var services = new ServiceCollection();
        services.AddEntityFrameworkNpgsql().AddEntityFrameworkPostgresExtensions()
            .AddEntityFrameworkPostgresExtensions();
        Assert.Single(services, d => d.ServiceType == typeof(IQuerySqlGeneratorFactory));
        using var provider = services.BuildServiceProvider();
        using var db = new TestContext(new DbContextOptionsBuilder<TestContext>()
            .UseNpgsql(Connection).UsePostgresExtensions().UseInternalServiceProvider(provider).Options);
        AssertEnabled(db);
    }

    [Fact]
    public void Explicit_Internal_Provider_Without_Registration_Is_Rejected()
    {
        using var provider = new ServiceCollection().AddEntityFrameworkNpgsql().BuildServiceProvider();
        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            using var db = new TestContext(new DbContextOptionsBuilder<TestContext>()
                .UseNpgsql(Connection).UsePostgresExtensions().UseInternalServiceProvider(provider).Options);
            _ = db.Model;
        });
        Assert.Contains("AddEntityFrameworkPostgresExtensions", error.Message);
    }

    [Fact]
    public void Missing_Npgsql_Is_Rejected()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            using var db = new TestContext(new DbContextOptionsBuilder<TestContext>()
                .UsePostgresExtensions().Options);
            _ = db.Model;
        });
        Assert.Contains("UseNpgsql", error.Message);
    }

    private static void AssertEnabled(TestContext db)
    {
        var factory = Assert.IsType<PostgresQuerySqlGeneratorFactory>(db.GetService<IQuerySqlGeneratorFactory>());
        Assert.IsType<PostgresQuerySqlGenerator>(factory.Create());
        Assert.IsType<CtePreprocessorFactory>(db.GetService<IQueryTranslationPreprocessorFactory>());
        Assert.IsType<CteTranslatingVisitorFactory>(db.GetService<IQueryableMethodTranslatingExpressionVisitorFactory>());
        Assert.IsType<CtePostprocessorFactory>(db.GetService<IQueryTranslationPostprocessorFactory>());
        Assert.DoesNotContain("WITH ", db.Messages.Where(m => m.Id > 0).ToQueryString());
    }

    public sealed class TestContext(DbContextOptions<TestContext> options) : DbContext(options)
    {
        public DbSet<Message> Messages => Set<Message>();
    }

    public sealed class Message
    {
        public int Id { get; set; }
    }
}
