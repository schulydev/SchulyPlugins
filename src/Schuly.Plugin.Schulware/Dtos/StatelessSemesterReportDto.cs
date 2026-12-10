namespace Schuly.Plugin.Schulware.Dtos
{
    public record StatelessSemesterReportDto(string Profile, int YearStart, int Half, string ClassName, IReadOnlyList<StatelessSemesterSubjectDto> Subjects, string? PromotionDecision, decimal? Average, int? AbsenceExcused, int? AbsenceUnexcused);
}
