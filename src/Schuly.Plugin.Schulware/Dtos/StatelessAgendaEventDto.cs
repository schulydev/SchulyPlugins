namespace Schuly.Plugin.Schulware.Dtos
{
    public record StatelessAgendaEventDto(string? Id, string? Title, string? StartDate, string? EndDate, string? Room, string? Type, string? Comment, string? Teachers = null);
}
