using System.Globalization;
using QuestionsHub.Blazor.Domain;
using QuestionsHub.Blazor.Utils;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>
/// Service responsible for renumbering questions and tours within a package.
/// Implements the single source of truth for ordering via OrderIndex fields: whatever positions a change leaves, afterwards
/// the tours of the package have 0..n-1 (ЩДК: warmup first, shootout last) and the questions of each tour 0..n-1, block after
/// block. Every change of a package's structure ends with it, because all pages read the order from the positions.
/// </summary>
public class PackageRenumberingService
{
    /// <summary>
    /// Renumbers all tours and questions of a package that is loaded with its tours, blocks and questions. The caller saves,
    /// together with the change that made it necessary.
    /// </summary>
    public void RenumberPackageInMemory(Package package)
    {
        if (package.Type == PackageType.Shvager)
        {
            RenumberShvagerPackage(package);
            return;
        }

        // 1. Ensure special tours are in correct positions (warmup first, shootout last)
        EnforceSpecialTourPositions(package);

        // 2. Renumber tours (display numbers for main tours)
        RenumberTours(package);

        // 3. Renumber questions based on numbering mode
        RenumberQuestions(package);
    }

    /// <summary>
    /// Renumbers a Своя гра package: themes get sequential numbers 1..N by OrderIndex,
    /// questions get values derived from position — (index + 1) × 10 (10, 20, 30, 40, 50...).
    /// Questions with a pinned value (see <see cref="ShvagerValues.IsPinned"/>) keep it but still
    /// occupy their slot, so their neighbours keep the value their position gives them.
    /// NumberingMode, special tour types, and blocks are not applicable and are ignored.
    /// </summary>
    private static void RenumberShvagerPackage(Package package)
    {
        var orderedTours = TourOrdering.InOrder(package.Tours);

        for (int i = 0; i < orderedTours.Count; i++)
        {
            var tour = orderedTours[i];
            tour.OrderIndex = i;
            tour.Number = (i + 1).ToString(CultureInfo.InvariantCulture);

            var orderedQuestions = TourOrdering.QuestionsInOrder(tour);
            for (int j = 0; j < orderedQuestions.Count; j++)
            {
                orderedQuestions[j].OrderIndex = j;

                if (ShvagerValues.IsPinned(orderedQuestions[j].Number))
                    continue;

                orderedQuestions[j].Number = ((j + 1) * 10).ToString(CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>
    /// Gives every tour its position: the warmup first, the regular tours in their order, the shootout last. There should be
    /// one of each special type; if there are more, they stay next to each other.
    /// </summary>
    private static void EnforceSpecialTourPositions(Package package)
    {
        var orderedTours = TourOrdering.InOrder(package.Tours).OrderBy(t => TourOrdering.TypeRank(t.Type)).ToList();

        for (int i = 0; i < orderedTours.Count; i++)
        {
            orderedTours[i].OrderIndex = i;
        }
    }

    /// <summary>
    /// Assigns sequential display numbers to regular tours (1, 2, 3...).
    /// Warmup tour gets "0", shootout tour gets "П" as display numbers.
    /// </summary>
    private static void RenumberTours(Package package)
    {
        var orderedTours = TourOrdering.InOrder(package.Tours);
        int mainTourNumber = 1;

        foreach (var tour in orderedTours)
        {
            switch (tour.Type)
            {
                case TourType.Warmup:
                    tour.Number = "0";
                    break;
                case TourType.Shootout:
                    tour.Number = "П";
                    break;
                default:
                    tour.Number = mainTourNumber.ToString(CultureInfo.InvariantCulture);
                    mainTourNumber++;
                    break;
            }
        }
    }

    /// <summary>
    /// Renumbers questions within the package based on the numbering mode.
    /// When a tour has blocks, questions are ordered by block OrderIndex first,
    /// then by question OrderIndex within each block.
    /// Warmup questions are always numbered independently (1..k).
    /// Shootout questions follow the package numbering mode.
    /// </summary>
    private static void RenumberQuestions(Package package)
    {
        if (package.NumberingMode == QuestionNumberingMode.Manual)
        {
            // Manual mode: don't change Question.Number, but still ensure OrderIndex consistency
            NormalizeQuestionOrderIndices(package);
            return;
        }

        var orderedTours = TourOrdering.InOrder(package.Tours);
        int globalQuestionNumber = 1;

        foreach (var tour in orderedTours)
        {
            var orderedQuestions = TourOrdering.QuestionsInOrder(tour);

            // Normalize OrderIndex to be sequential (0, 1, 2...)
            for (int i = 0; i < orderedQuestions.Count; i++)
            {
                orderedQuestions[i].OrderIndex = i;
            }

            if (tour.Type == TourType.Warmup)
            {
                // Warmup questions: numbered 1..k within the warmup tour (always independent)
                for (int i = 0; i < orderedQuestions.Count; i++)
                {
                    orderedQuestions[i].Number = (i + 1).ToString(CultureInfo.InvariantCulture);
                }
            }
            else
            {
                // Regular and shootout tour questions follow the package numbering mode
                if (package.NumberingMode == QuestionNumberingMode.Global)
                {
                    // Global: continue numbering from where we left off
                    for (int i = 0; i < orderedQuestions.Count; i++)
                    {
                        orderedQuestions[i].Number = globalQuestionNumber.ToString(CultureInfo.InvariantCulture);
                        globalQuestionNumber++;
                    }
                }
                else // PerTour
                {
                    // PerTour: start from 1 for each tour
                    for (int i = 0; i < orderedQuestions.Count; i++)
                    {
                        orderedQuestions[i].Number = (i + 1).ToString(CultureInfo.InvariantCulture);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Normalizes OrderIndex values for all questions in the package to be sequential within each tour.
    /// Respects block ordering when blocks are present.
    /// </summary>
    private static void NormalizeQuestionOrderIndices(Package package)
    {
        foreach (var tour in package.Tours)
        {
            var orderedQuestions = TourOrdering.QuestionsInOrder(tour);
            for (int i = 0; i < orderedQuestions.Count; i++)
            {
                orderedQuestions[i].OrderIndex = i;
            }
        }
    }
}
