using Microsoft.Extensions.Configuration;
using Schuly.Plugin.Shared;
using Schuly.Plugin.Shared.Provisioning;

namespace Schuly.Plugin.Moodle.Services
{
    public enum MoodleSignIn { Password, Microsoft }

    public sealed record MoodleInstance(string Url, string Name, MoodleSignIn SignIn);

    /// <summary>The Moodle sites the operator allows (<c>Moodle:Instances</c>). Nothing else is offered or contacted.</summary>
    public sealed class MoodleInstances(IConfiguration configuration)
    {
        public IReadOnlyList<MoodleInstance> All { get; } = configuration.GetSection("Moodle:Instances").GetChildren()
            .Select(s => (Url: InstanceUrl.Canonical(s["Url"]), Name: s["Name"], SignIn: s["SignIn"]))
            .Where(s => BaseUrlGuard.IsAllowed(s.Url))
            .Select(s => new MoodleInstance(s.Url, string.IsNullOrWhiteSpace(s.Name) ? InstanceUrl.Host(s.Url) : s.Name!, string.Equals(s.SignIn, "Microsoft", StringComparison.OrdinalIgnoreCase) ? MoodleSignIn.Microsoft : MoodleSignIn.Password))
            .DistinctBy(i => i.Url)
            .ToList();

        public MoodleInstance? Find(string? url) => string.IsNullOrWhiteSpace(url) ? null : All.FirstOrDefault(i => i.Url == InstanceUrl.Canonical(url));
    }
}
