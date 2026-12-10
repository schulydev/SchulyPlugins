using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Schuly.Plugin.Schulware.Client.Models;
using Schuly.Plugin.Schulware.Controllers;
using Xunit;

namespace Schuly.Plugins.Linking.Tests
{
    public class SchulwareStatelessDataTests
    {
        private sealed class NoHttpFactory : IHttpClientFactory
        {
            public HttpClient CreateClient(string name) => throw new InvalidOperationException("No request expected");
        }

        private static StatelessDataController Controller(string? token, string? baseUrl)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection([new KeyValuePair<string, string?>("SchulwareApi:BaseUrl", "http://schulware:8000")]).Build();
            var controller = new StatelessDataController(new NoHttpFactory(), config, NullLogger<StatelessDataController>.Instance) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
            if (token is not null) controller.Request.Headers["X-Plugin-Token"] = token;
            if (baseUrl is not null) controller.Request.Headers["X-Provider-Base-Url"] = baseUrl;
            return controller;
        }

        [Fact]
        public async Task New_endpoints_reject_requests_without_the_token_header()
        {
            var controller = Controller(null, "https://school.example.ch");
            Assert.IsType<BadRequestObjectResult>(await controller.SemesterReports());
            Assert.IsType<BadRequestObjectResult>(await controller.Documents());
            Assert.IsType<BadRequestObjectResult>(await controller.DownloadDocument("x"));
        }

        [Fact]
        public async Task Download_without_an_id_is_a_bad_request_or_unreachable_but_never_a_file()
        {
            var result = await Controller("t", "https://school.example.ch").DownloadDocument(null);
            Assert.IsNotType<FileContentResult>(result);
        }

        [Fact]
        public void Semester_reports_are_grouped_per_certificate_with_subjects()
        {
            var rows = new List<CertificateGradeDto>
            {
                new() { CertificateId = "c1", Profile = "FMS", SemesterTitle = "1. 25/26", Class = "F1a", AverageGrade = "4.5", PromotionDecision = "promoviert", AbsenceExcused = 2, AbsenceUnexcused = 1, Subject = "D (r) - Deutsch", Grade = "5" },
                new() { CertificateId = "c1", Profile = "FMS", SemesterTitle = "1. 25/26", Class = "F1a", Subject = "E", Label = "Englisch", Grade = "-" },
                new() { CertificateId = "bad", Profile = "FMS", SemesterTitle = "garbage", Subject = "M" },
                new() { CertificateId = null, Subject = "X" },
            };

            var reports = StatelessDataController.MapSemesterReports(rows);

            var report = Assert.Single(reports);
            Assert.Equal(("FMS", 2025, 1, "F1a"), (report.Profile, report.YearStart, report.Half, report.ClassName));
            Assert.Equal(4.5m, report.Average);
            Assert.Equal(2, report.AbsenceExcused);
            Assert.Equal(2, report.Subjects.Count);
            Assert.Equal("Deutsch", report.Subjects[0].Name);
            Assert.Equal(5m, report.Subjects[0].Grade);
            Assert.Equal("-", report.Subjects[1].GradeText);
        }

        [Fact]
        public void Documents_get_stable_ids_and_skip_untitled_entries()
        {
            var entries = new List<FilestoreEntryDto>
            {
                new() { Title = "Zeugnis", Category = "Zeugnis", File = new FilestoreFileDto { Name = "z.pdf" } },
                new() { File = new FilestoreFileDto { Name = "scan.pdf" } },
                new() { Title = null, File = null },
            };

            var first = StatelessDataController.ToDocuments(entries);
            var second = StatelessDataController.ToDocuments(entries);

            Assert.Equal(2, first.Count);
            Assert.Equal(first.Select(d => d.Id), second.Select(d => d.Id));
            Assert.Equal("scan.pdf", StatelessDataController.MapDocument(first[1].Id, first[1].Entry).Title);
            Assert.Equal("Zeugnis", StatelessDataController.MapDocument(first[0].Id, first[0].Entry).Category);
        }
    }
}
