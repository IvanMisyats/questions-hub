using FluentAssertions;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>The order that the package page, the results, the statistics and the training share.</summary>
public class TourOrderingTests
{
    private static Question Question(int id, int orderIndex, int? blockId = null) =>
        new() { Id = id, OrderIndex = orderIndex, BlockId = blockId, Number = $"{100 - id}", Text = "", Answer = "" };

    [Fact]
    public void InOrder_GoesByPosition_WhateverTheNumbersAndTypesSay()
    {
        var second = new Tour { Id = 1, Number = "1", OrderIndex = 1 };
        var third = new Tour { Id = 2, Number = "0", OrderIndex = 2, Type = TourType.Warmup };
        var first = new Tour { Id = 3, Number = "П", OrderIndex = 0, Type = TourType.Shootout };

        TourOrdering.InOrder([second, third, first]).Should().Equal(first, second, third);
    }

    [Fact]
    public void InOrder_EqualPositions_GoById()
    {
        var older = new Tour { Id = 5, Number = "2", OrderIndex = 1 };
        var newer = new Tour { Id = 9, Number = "1", OrderIndex = 1 };

        TourOrdering.InOrder([newer, older]).Should().Equal(older, newer);
        TourOrdering.InOrder([older, newer]).Should().Equal(older, newer);
    }

    [Fact]
    public void QuestionsInOrder_NoBlocks_GoByPosition_ThenById()
    {
        var tour = new Tour { Number = "1", Questions = [Question(3, 1), Question(1, 2), Question(2, 1), Question(4, 0)] };

        TourOrdering.QuestionsInOrder(tour).Select(q => q.Id).Should().Equal(4, 2, 3, 1);
    }

    [Fact]
    public void QuestionsInOrder_Blocks_GoBlockAfterBlock_EvenWhenPositionsRestartInEach()
    {
        var tour = new Tour
        {
            Number = "1",
            Blocks = [new Block { Id = 7, OrderIndex = 1 }, new Block { Id = 8, OrderIndex = 0 }],
            Questions =
            [
                Question(1, 0), // outside the blocks
                Question(2, 0, 7), Question(3, 1, 7),
                Question(9, 1, 8), Question(4, 1, 8), Question(5, 0, 8), // 9 and 4 have the same position
                Question(6, 0, 99) // a block of another tour
            ]
        };

        TourOrdering.QuestionsInOrder(tour).Select(q => q.Id).Should().Equal(5, 4, 9, 2, 3, 1, 6);
    }

    [Fact]
    public void QuestionsInOrder_BlocksNotSavedYet_AreToldApartByReference()
    {
        var first = new Block { OrderIndex = 0 };
        var second = new Block { OrderIndex = 1 };
        var a = Question(1, 0);
        var b = Question(2, 0);
        a.Block = second;
        b.Block = first;
        var tour = new Tour { Number = "1", Blocks = [first, second], Questions = [a, b] };

        TourOrdering.QuestionsInOrder(tour).Should().Equal(b, a);
    }
}
