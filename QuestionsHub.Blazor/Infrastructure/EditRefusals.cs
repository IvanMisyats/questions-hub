using QuestionsHub.Blazor.Domain;

namespace QuestionsHub.Blazor.Infrastructure;

/// <summary>What the editor's services answer when something the page shows is no longer in the package.</summary>
internal static class EditRefusals
{
    public const string PackageGone = "Пакет уже видалено.";
    public const string BlockGone = "Цей блок уже видалено.";
    public const string QuestionGone = "Це запитання вже видалено.";

    public static string TourGone(PackageType? type) =>
        type == PackageType.Shvager ? "Цю тему вже видалено." : "Цей тур уже видалено.";
}
