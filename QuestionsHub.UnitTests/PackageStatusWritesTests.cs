using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace QuestionsHub.UnitTests;

/// <summary>
/// Only <c>PackagePublisher</c> publishes, always under the package's lock: "one Telegram post per publication" relies on it.
/// And a page that writes back the status it once read undoes a publication made elsewhere. So every place that assigns a
/// package's status is known here.
/// </summary>
public partial class PackageStatusWritesTests
{
    [Fact]
    public void AStatusIsAssigned_OnlyInTheKnownPlaces()
    {
        var writes = AppSourceFiles.All(".razor", ".cs")
            .Where(f => !f.Path.Contains("Migrations", StringComparison.Ordinal))
            .SelectMany(f => StatusWrite().Matches(f.Text).Select(m => $"{Path.GetFileName(f.Path)}: {m.Value}"));

        writes.Should().BeEquivalentTo(
            // The database
            "PackagePublisher.cs: package.Status = PackageStatus.Published",
            "PackageManagementService.cs: package.Status = status",
            // The editor page's own copy, after the database was changed
            "ManagePackageDetail.razor: _package.Status = PackageStatus.Published",
            "ManagePackageDetail.razor: _package.Status = newStatus",
            // New packages
            "ManagePackageDetail.razor: Status = PackageStatus.Draft",
            "ManagePackages.razor: Status = PackageStatus.Draft",
            "PackageDbImporter.cs: Status = PackageStatus.Draft",
            "Package.cs: Status { get; set; } = PackageStatus.Draft");
    }

    /// <summary>
    /// An assignment to anything called <c>Status</c>, whatever the variable is called, or a bulk update of it.
    /// The status of an import job is the one other status that the app assigns.
    /// </summary>
    [GeneratedRegex(@"(\b\w+\.)?\bStatus\s*(\{[^}]*\}\s*)?=(?![=>])\s*(?!ImportJobStatus)[\w.]+|SetProperty\(\s*\w+\s*=>\s*\w+\.Status\b[^;]*PackageStatus")]
    private static partial Regex StatusWrite();
}
