namespace Schuly.Plugin.Moodle.Data
{
    /// <summary>A linked Moodle account. The token lives in the vault (<see cref="Services.MoodleTokenStore"/>), never here.</summary>
    public class MoodleAccount
    {
        public Guid Id { get; set; }
        public Guid ApplicationUserId { get; set; }
        public required string Site { get; set; }
        public int MoodleUserId { get; set; }
        public string? FullName { get; set; }
        public Guid? SchoolUserId { get; set; }

        /// <summary>The linked Microsoft account that renews the token; null for a password sign-in.</summary>
        public Guid? MicrosoftAccountId { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? LastSyncAt { get; set; }
        public string? LastSyncStatus { get; set; }
        public string? LastSyncError { get; set; }
    }
}
