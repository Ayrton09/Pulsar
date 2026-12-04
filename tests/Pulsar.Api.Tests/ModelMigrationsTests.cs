using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pulsar.Api.Tests.Infrastructure;
using Pulsar.Infrastructure.Persistence;

namespace Pulsar.Api.Tests;

/// <summary>
/// The entities and the migrations say the same (audit of 1.1.4): a column or a value of a list added to the model without
/// its migration would only show when the panel writes it, on an installation.
/// </summary>
public sealed class ModelMigrationsTests(PulsarApiFactory factory) : IClassFixture<PulsarApiFactory>
{
    [DatabaseFact]
    public async Task EveryChangeOfTheModelHasItsMigration()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PulsarDbContext>();

        Assert.False(db.Database.HasPendingModelChanges(), "The model changed without a migration: add one (dotnet ef migrations add).");
    }
}
