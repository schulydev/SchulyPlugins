using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Schuly.Plugin.Moodle.Data
{
    internal sealed class MoodleDbContextFactory : IDesignTimeDbContextFactory<MoodleDbContext>
    {
        public MoodleDbContext CreateDbContext(string[] args)
        {
            var options = new DbContextOptionsBuilder<MoodleDbContext>()
                .UseNpgsql("Host=localhost;Database=moodle_design;Username=postgres;Password=postgres")
                .Options;
            return new MoodleDbContext(options);
        }
    }
}
