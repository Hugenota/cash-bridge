using Microsoft.Extensions.Time.Testing;

namespace CashBridge.IntegrationTests.Infrastructure;

internal static class TestClock
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    extension(FakeTimeProvider clock)
    {
        /// <summary>
        /// Moves the clock and returns when all timers that are due have run. <see cref="FakeTimeProvider.Advance"/> alone
        /// returns at once when another thread is just using the clock, and that thread runs the timers later. When the clock
        /// moves again in the middle of a periodic timer, that timer skips a tick, and on a clock that stands still it never
        /// comes back.
        /// </summary>
        public void AdvanceAndSettle(TimeSpan time)
        {
            clock.Advance(time);

            // Due now, so the clock runs it after everything that was due before.
            var settled = new TaskCompletionSource();
            using var last = clock.CreateTimer(_ => settled.SetResult(), null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            settled.Task.Wait(Patience).ShouldBeTrue("A timer of the test clock did not finish.");
        }
    }
}
