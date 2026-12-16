using System;

namespace XboxDiscordPresence.Tests
{
    internal sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public TestTimeProvider(DateTimeOffset? initialUtc = null)
        {
            _utcNow = initialUtc ?? new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
