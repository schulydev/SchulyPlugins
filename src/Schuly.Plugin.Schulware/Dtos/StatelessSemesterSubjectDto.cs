namespace Schuly.Plugin.Schulware.Dtos
{
    public record StatelessSemesterSubjectDto(string Code, string Name, decimal? Grade, string? GradeText, string? Type);
}
