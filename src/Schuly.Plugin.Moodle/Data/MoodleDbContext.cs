using Microsoft.EntityFrameworkCore;

namespace Schuly.Plugin.Moodle.Data
{
    public class MoodleDbContext(DbContextOptions<MoodleDbContext> options) : DbContext(options)
    {
        public DbSet<MoodleAccount> Accounts { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<MoodleAccount>(entity =>
            {
                entity.HasKey(a => a.Id);
                entity.Property(a => a.Site).HasMaxLength(200);
                entity.Property(a => a.FullName).HasMaxLength(200);
                entity.Property(a => a.LastSyncStatus).HasMaxLength(40);
                entity.Property(a => a.LastSyncError).HasMaxLength(500);
                entity.HasIndex(a => new { a.ApplicationUserId, a.Site }).IsUnique();
            });
        }
    }
}
