using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using QuestionsHub.Blazor.Data;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Infrastructure;
using QuestionsHub.IntegrationTests.Infrastructure;
using Xunit;

namespace QuestionsHub.IntegrationTests;

/// <summary>
/// The editor's drag-reorder of blocks within a tour. Blocks are unique by (tour, position), so a reorder
/// saved in one step is a cycle EF refuses to order; the InMemory unit tests cannot see that.
/// </summary>
[Collection(IntegrationCollection.Name)]
public sealed class BlockReorderPostgresTests(PostgresFixture database)
{
    private QuestionsHubAppFactory CreateFactory()
    {
        database.SkipIfUnavailable();
        return new QuestionsHubAppFactory(database);
    }

    /// <summary>Tour 2 of the test package with three blocks: А (0), Б (1), В (2).</summary>
    private static async Task<(int TourId, int A, int B, int C)> SeedThreeBlocks(QuestionsHubAppFactory factory)
    {
        var package = await TestData.CreatePackage(factory, ownerId: null);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        var tour = await db.Tours.Include(t => t.Blocks).SingleAsync(t => t.PackageId == package.Id && t.OrderIndex == 1);
        var b = new Block { TourId = tour.Id, OrderIndex = 1, Name = "Блок Б" };
        var c = new Block { TourId = tour.Id, OrderIndex = 2, Name = "Блок В" };
        db.Blocks.AddRange(b, c);
        await db.SaveChangesAsync();
        return (tour.Id, tour.Blocks.Single(x => x.Name == "Блок А").Id, b.Id, c.Id);
    }

    private static async Task<int[]> BlockOrder(QuestionsHubAppFactory factory, int tourId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>();
        return await db.Blocks.Where(b => b.TourId == tourId).OrderBy(b => b.OrderIndex).Select(b => b.Id).ToArrayAsync();
    }

    private static async Task<PackageManagementService.OperationResult> Reorder(QuestionsHubAppFactory factory, int tourId, int[] blockIds)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PackageManagementService>().ReorderBlocks(tourId, blockIds);
    }

    [SkippableFact]
    public async Task Reorder_SwapsAndRotations_AreSaved()
    {
        await using var factory = CreateFactory();
        var (tourId, a, b, c) = await SeedThreeBlocks(factory);

        var swap = await Reorder(factory, tourId, [b, a, c]);
        swap.Success.Should().BeTrue(swap.ErrorMessage);
        (await BlockOrder(factory, tourId)).Should().Equal(b, a, c);

        var rotation = await Reorder(factory, tourId, [c, b, a]);
        rotation.Success.Should().BeTrue(rotation.ErrorMessage);
        (await BlockOrder(factory, tourId)).Should().Equal(c, b, a);
    }

    [SkippableFact]
    public async Task Reorder_BlocksNotListed_FollowInTheirOrder_AndUnknownIdsAreIgnored()
    {
        await using var factory = CreateFactory();
        var (tourId, a, b, c) = await SeedThreeBlocks(factory);

        var result = await Reorder(factory, tourId, [c, 999_999]);
        result.Success.Should().BeTrue(result.ErrorMessage);

        (await BlockOrder(factory, tourId)).Should().Equal(c, a, b);
        using var scope = factory.Services.CreateScope();
        var positions = await scope.ServiceProvider.GetRequiredService<QuestionsHubDbContext>().Blocks
            .Where(x => x.TourId == tourId).OrderBy(x => x.OrderIndex).Select(x => x.OrderIndex).ToArrayAsync();
        positions.Should().Equal(0, 1, 2);
    }
}
