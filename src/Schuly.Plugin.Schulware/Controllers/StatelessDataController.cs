using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Schuly.Plugin.Abstractions;
using Schuly.Plugin.Schulware.Client;
using Schuly.Plugin.Schulware.Client.Models;
using Schuly.Plugin.Schulware.Dtos;
using Schuly.Plugin.Schulware.Infrastructure;
using Schuly.Plugin.Schulware.Services;
using Schuly.Plugin.Shared;

namespace Schuly.Plugin.Schulware.Controllers
{
    [ApiController]
    [AllowAnonymous]
    [Route("api/plugins/schulware/stateless")]
    public class StatelessDataController(IHttpClientFactory httpClientFactory, IConfiguration configuration, ILogger<StatelessDataController> logger) : ControllerBase
    {
        private string ProxyBaseUrl =>
            SchulwareApiUrl.Required(configuration);

        [HttpGet("grades")]
        public Task<IActionResult> Grades() => ProxyAsync(async c =>
            (await c.Api.Mobile.Grades.GetAsync() ?? []).Select(MapGrade).ToList());

        [HttpGet("exams")]
        public Task<IActionResult> Exams() => ProxyAsync(async c =>
            (await c.Api.Mobile.Exams.GetAsync() ?? []).Select(MapExam).ToList());

        [HttpGet("absences")]
        public Task<IActionResult> Absences() => ProxyAsync(async c =>
            (await c.Api.Mobile.Absences.GetAsync() ?? []).Select(MapAbsence).ToList());

        [HttpGet("agenda")]
        public Task<IActionResult> Agenda() => ProxyAsync(async c =>
            (await c.Api.Mobile.Agenda.GetAsync() ?? []).Select(MapEvent).ToList());

        [HttpGet("userinfo")]
        public Task<IActionResult> UserInfo() => ProxyAsync(async c =>
            MapUserInfo(await c.Api.Mobile.UserInfo.GetAsync()));

        [HttpGet("semester-reports")]
        public Task<IActionResult> SemesterReports() => ProxyAsync(async c => MapSemesterReports(await c.Api.Mobile.Certificates.GetAsync()));

        [HttpGet("documents")]
        public Task<IActionResult> Documents() => ProxyAsync(async c =>
            ToDocuments(await c.Api.Mobile.Filestore.GetAsync()).Select(d => MapDocument(d.Id, d.Entry)).ToList());

        [HttpGet("documents/download")]
        public Task<IActionResult> DownloadDocument([FromQuery] string? id) => ProxyResultAsync(async c =>
        {
            if (string.IsNullOrWhiteSpace(id))
                return BadRequest(ApiError.InvalidRequest("Missing id query parameter"));
            var match = ToDocuments(await c.Api.Mobile.Filestore.GetAsync()).FirstOrDefault(d => d.Id == id);
            if (match.Entry is null || !DataUri.TryDecode(match.Entry.File?.Content, out var bytes, out var contentType))
                return NotFound();
            var fileName = match.Entry.File?.Name;
            return File(bytes, contentType, string.IsNullOrWhiteSpace(fileName) ? "document" : fileName);
        });

        private Task<IActionResult> ProxyAsync<T>(Func<SchulwareApiClient, Task<T>> fetch) => ProxyResultAsync(async c => Ok(await fetch(c)));

        private async Task<IActionResult> ProxyResultAsync(Func<SchulwareApiClient, Task<IActionResult>> fetch)
        {
            var token = Request.Headers["X-Plugin-Token"].ToString();
            var schulnetzBaseUrl = Request.Headers["X-Provider-Base-Url"].ToString();
            if (string.IsNullOrWhiteSpace(token))
                return BadRequest(ApiError.InvalidRequest("Missing X-Plugin-Token header"));
            if (string.IsNullOrWhiteSpace(schulnetzBaseUrl))
                return BadRequest(ApiError.InvalidRequest("Missing X-Provider-Base-Url header"));
            if (!BaseUrlGuard.IsAllowed(schulnetzBaseUrl))
                return BadRequest(ApiError.InvalidRequest("Provider base URL is not allowed"));

            try
            {
                var client = SchulwareApiClientFactory.Create(
                    httpClientFactory, ProxyBaseUrl, schulnetzBaseUrl.TrimEnd('/'), token);
                return await fetch(client);
            }
            catch (Exception ex) when (!HttpContext.RequestAborted.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Stateless Schulware proxy request failed");
                return StatusCode(StatusCodes.Status502BadGateway, ApiError.Unreachable());
            }
        }

        private static StatelessGradeDto MapGrade(GradeDto g) => new(
            g.Id, g.ExamId, g.Subject ?? g.Course, g.Mark, g.Date, g.Comment, g.Points,
            g.ClassGrade is { } average ? Math.Round((decimal)average, 3) : null);

        private static StatelessExamDto MapExam(ExamDto e) => new(
            e.Id,
            string.IsNullOrWhiteSpace(e.Text) ? e.CourseName : e.Text,
            e.CourseName, e.StartDate, e.EndDate, e.RoomToken, e.Comment, e.EventType);

        private static StatelessAbsenceDto MapAbsence(AbsenceDto a) => new(
            a.Id, a.DateFrom, a.DateTo, a.Reason ?? a.Category ?? a.Comment, a.Subject, a.IsExcused);

        private static StatelessAgendaEventDto MapEvent(EventDto e) => new(
            e.Id, e.CourseName ?? e.Text ?? e.TimetableText, e.StartDate, e.EndDate, e.RoomToken, e.EventType, e.Comment,
            e.Teachers is { Count: > 0 } names ? string.Join(", ", names) : null);

        internal static List<StatelessSemesterReportDto> MapSemesterReports(IEnumerable<CertificateGradeDto>? rows) => (rows ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r.CertificateId))
            .GroupBy(r => r.CertificateId!)
            .Select(SemesterReportsSyncService.ToReport)
            .OfType<SemesterReportRecord>()
            .Select(r =>
            {
                var (profile, yearStart, half, className, subjects, decision, average, excused, unexcused) = r;
                return new StatelessSemesterReportDto(profile, yearStart, half, className, subjects.Select(s =>
                {
                    var (code, name, grade, gradeText, type) = s;
                    return new StatelessSemesterSubjectDto(code, name, grade, gradeText, type);
                }).ToList(), decision, average, excused, unexcused);
            })
            .ToList();

        /// <summary>Lists filestore entries with the same stable ids the synced documents use.</summary>
        internal static List<(string Id, FilestoreEntryDto Entry)> ToDocuments(IEnumerable<FilestoreEntryDto>? entries) => (entries ?? [])
            .Where(e => !string.IsNullOrWhiteSpace(string.IsNullOrWhiteSpace(e.Title) ? e.File?.Name : e.Title))
            .Select(e => (ExternalIds.Of("document", string.IsNullOrWhiteSpace(e.Title) ? e.File?.Name : e.Title, e.File?.Name), e))
            .ToList();

        internal static StatelessDocumentDto MapDocument(string id, FilestoreEntryDto e) => new(
            id, (string.IsNullOrWhiteSpace(e.Title) ? e.File?.Name : e.Title)!, e.File?.Name, e.Category, e.Comment, e.Date);

        private static StatelessUserInfoDto MapUserInfo(UserInfoDto? u) => new(
            u?.FirstName, u?.LastName, u?.Email, u?.EntryDate);
    }
}
