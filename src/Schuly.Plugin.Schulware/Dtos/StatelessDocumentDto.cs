namespace Schuly.Plugin.Schulware.Dtos
{
    public record StatelessDocumentDto(string Id, string Title, string? FileName, string? Category, string? Comment, string? Date);
}
