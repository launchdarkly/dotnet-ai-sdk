using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LaunchDarkly.AI.Server.Internal;
using LaunchDarkly.AI.TestHelpers;
using Xunit;

namespace LaunchDarkly.AI.Server.Tests
{
    /// <summary>
    /// A failed or cancelled invocation sends its error and duration once, never a success, and then
    /// the tokens the handler reported spending before it ended.
    /// </summary>
    public class FailedInvokeTrackingTests : InvokeHarness
    {
        private const string Duration = "$ld:ai:duration:total";
        private const string Success = "$ld:ai:generation:success";
        private const string Error = "$ld:ai:generation:error";
        private const string TokensTotal = "$ld:ai:tokens:total";
        private const string TokensInput = "$ld:ai:tokens:input";
        private const string TokensOutput = "$ld:ai:tokens:output";

        // A handler that reports what it spent to the SDK's sink, then throws.
        private ProviderHandler SpendingThenThrowing(IReadOnlyDictionary<string, object?> spent, Exception error) =>
            LdAi.CreateHandler(new ProvidesFor("OpenAI", HandlerModes.Messages), (request, _) =>
            {
                Calls.Add(request);
                SpentUsage.Report(request.Variables, spent);
                return Task.FromException<HandlerResult>(error);
            });

        [Fact]
        public async Task CancelledInvokeSendsErrorAndDurationOnceAndNoSuccess()
        {
            SetVariation();
            var cancel = new OperationCanceledException("stopped");

            var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() => InvokeAsync(Throwing(cancel)));

            Assert.Same(cancel, thrown);
            Assert.Single(Fake.Events(Error));
            Assert.Single(Fake.Events(Duration));
            Assert.Empty(Fake.Events(Success));
            Assert.Empty(Fake.EventsStartingWith("$ld:ai:tokens:"));
        }

        [Fact]
        public async Task CancelledAfterSpendingSendsTheSpentTokensOnce()
        {
            SetVariation();
            var spent = Fixtures.Usage(("input_tokens", 3), ("output_tokens", 2));

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                InvokeAsync(SpendingThenThrowing(spent, new OperationCanceledException())));

            Assert.Equal(5.0, Assert.Single(Fake.Events(TokensTotal)).Metric);
            Assert.Equal(3.0, Assert.Single(Fake.Events(TokensInput)).Metric);
            Assert.Equal(2.0, Assert.Single(Fake.Events(TokensOutput)).Metric);
            Assert.Empty(Fake.Events(Success));
        }

        [Fact]
        public async Task SpentTokensFollowTheErrorAndDurationEvents()
        {
            SetVariation();
            var spent = Fixtures.Usage(("input_tokens", 3), ("output_tokens", 2));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                InvokeAsync(SpendingThenThrowing(spent, new InvalidOperationException("boom"))));

            var runEvents = new HashSet<string> { Duration, Success, Error, TokensTotal, TokensInput, TokensOutput };
            var names = Fake.Tracks.Select(t => t.Name).Where(runEvents.Contains).ToList();
            Assert.Equal(new[] { Duration, Error, TokensTotal, TokensInput, TokensOutput }, names);
            var runId = Assert.Single(Fake.Events(Error)).DataString("runId");
            Assert.All(Fake.EventsStartingWith("$ld:ai:tokens:"), e => Assert.Equal(runId, e.DataString("runId")));
        }

        [Fact]
        public async Task FailureBeforeAnyUsageSendsNoTokenEvents()
        {
            SetVariation();

            await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeAsync(Throwing(new InvalidOperationException("boom"))));

            Assert.Single(Fake.Events(Error));
            Assert.Empty(Fake.EventsStartingWith("$ld:ai:tokens:"));
        }

        [Fact]
        public async Task ZeroSpentTokensAreSkipped()
        {
            SetVariation();
            var spent = Fixtures.Usage(("input_tokens", 4), ("output_tokens", 0));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                InvokeAsync(SpendingThenThrowing(spent, new InvalidOperationException("boom"))));

            Assert.Equal(4.0, Assert.Single(Fake.Events(TokensInput)).Metric);
            Assert.Empty(Fake.Events(TokensOutput));
        }

        [Fact]
        public async Task SpentCacheTokensFoldIntoInput()
        {
            SetVariation();
            var spent = Fixtures.Usage(("input_tokens", 6), ("cache_read_input_tokens", 4), ("output_tokens", 2));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                InvokeAsync(SpendingThenThrowing(spent, new InvalidOperationException("boom"))));

            Assert.Equal(10.0, Assert.Single(Fake.Events(TokensInput)).Metric);
            Assert.Equal(12.0, Assert.Single(Fake.Events(TokensTotal)).Metric);
        }

        [Fact]
        public async Task TheSinkIsSdkOwned()
        {
            SetVariation();
            var callerValue = Fixtures.Usage(("input_tokens", 999), ("output_tokens", 999));

            await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeAsync(
                Throwing(new InvalidOperationException("boom")),
                variables: new Dictionary<string, object?> { [Variables.LdSpentUsage] = callerValue }));

            Assert.IsType<SpentUsage>(Assert.Single(Calls).Variables[Variables.LdSpentUsage]);
            Assert.Empty(Fake.EventsStartingWith("$ld:ai:tokens:"));
        }

        [Fact]
        public async Task ASuccessIgnoresTheSinkAndTracksTheReturnedUsage()
        {
            SetVariation();
            var handler = LdAi.CreateHandler(new ProvidesFor("OpenAI", HandlerModes.Messages), (request, _) =>
            {
                SpentUsage.Report(request.Variables, Fixtures.Usage(("input_tokens", 50), ("output_tokens", 50)));
                return Task.FromResult(new HandlerResult { Output = "ok", Usage = Fixtures.Usage(("input_tokens", 1), ("output_tokens", 1)) });
            });

            await InvokeAsync(handler);

            Assert.Single(Fake.Events(Success));
            Assert.Equal(2.0, Assert.Single(Fake.Events(TokensTotal)).Metric);
        }

        [Fact]
        public void ReportingWithNoSinkDoesNothing()
        {
            SpentUsage.Report(null, Fixtures.Usage(("input_tokens", 1)));
            SpentUsage.Report(new Dictionary<string, object?> { [Variables.LdSpentUsage] = "not a sink" }, Fixtures.Usage(("input_tokens", 1)));
        }
    }
}
