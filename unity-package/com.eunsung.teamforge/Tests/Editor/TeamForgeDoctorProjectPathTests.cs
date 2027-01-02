using System.IO;
using NUnit.Framework;

namespace EunSung.TeamForge
{
    public sealed class TeamForgeDoctorProjectPathTests
    {
        [Test]
        [Category("Trial")] public void ReportsTheEditorProjectRatherThanItsAssetsFolder()
        {
            var project = Path.Combine(Path.GetPathRoot(Path.GetTempPath()), "TeamForge 한글 Project");
            var result = TeamForgeDoctor.CaptureProjectPath(Path.Combine(project, "Assets"));
            Assert.That(result.Level, Is.EqualTo(TeamForgeDoctorLevel.Pass));
            Assert.That(result.Message, Is.EqualTo(project));
        }

        [TestCase(119, TeamForgeDoctorLevel.Pass)]
        [TestCase(120, TeamForgeDoctorLevel.Warning)]
        [Category("Trial")] public void AppliesExistingWarningBoundaryToTheProjectRoot(int length, TeamForgeDoctorLevel level)
        {
            var volume = Path.GetPathRoot(Path.GetTempPath());
            var project = Path.Combine(volume, new string('a', length - volume.Length));
            var result = TeamForgeDoctor.CaptureProjectPath(Path.Combine(project, "Assets"));
            Assert.That(result.Level, Is.EqualTo(level));
            if (level == TeamForgeDoctorLevel.Warning)
                Assert.That(result.Message, Does.StartWith($"{length} chars"));
        }

        [Test]
        [Category("Trial")] public void CopiedReportOmitsTheLocalProjectPathWithoutHidingWarnings()
        {
            var volume = Path.GetPathRoot(Path.GetTempPath());
            var project = Path.Combine(volume, "TeamForge private local path");
            var pathCheck = TeamForgeDoctor.CaptureProjectPath(Path.Combine(project, "Assets"));
            var longProject = Path.Combine(volume, new string('a', 120 - volume.Length));
            var warning = TeamForgeDoctor.CaptureProjectPath(Path.Combine(longProject, "Assets"));
            var report = TeamForgeDoctor.BuildReport(new[] { pathCheck, warning });
            Assert.That(pathCheck.Message, Is.EqualTo(project));
            Assert.That(report, Does.Not.Contain(project));
            Assert.That(report, Does.Contain("[Pass] Project path: Verified; full path omitted."));
            Assert.That(report, Does.Contain("[Warning] Project path: 120 chars"));
        }

        [Test]
        [Category("Trial")] public void MissingAssetsPathDoesNotFallBackToTheWorkingDirectory()
        {
            var result = TeamForgeDoctor.CaptureProjectPath(string.Empty);
            Assert.That(result.Level, Is.EqualTo(TeamForgeDoctorLevel.Fail));
            Assert.That(result.Message, Does.Contain("Could not resolve Project path"));
        }
    }
}
