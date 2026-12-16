using System;
using System.Diagnostics;

namespace LaunchDarkly.AI.Server.Internal
{
    /// <summary>
    /// How a failed or cancelled run labels the spans it ends: ERROR, the exception event,
    /// <c>error.type</c> (the exception's type name, or <c>cancelled</c> for a cancellation, with
    /// <c>launchdarkly.run.cancelled</c>) and <c>http.response.status_code</c> when the error has one.
    /// Shared by handler runs and code-defined runs, so both label a failure the same way.
    /// </summary>
    internal static class RunFailure
    {
        /// <summary>The <c>error.type</c> of a span a cancellation ended.</summary>
        internal const string CancelledType = "cancelled";

        /// <summary>Whether <paramref name="error"/> is a cancellation: an <see cref="OperationCanceledException"/>.</summary>
        internal static bool IsCancellation(Exception error) => error is OperationCanceledException;

        /// <summary>Records <paramref name="error"/> on a span the failure ends. Never throws.</summary>
        internal static void Record(Activity? activity, Exception error)
        {
            if (activity == null)
            {
                return;
            }

            Telemetry.RecordError(activity, error);
            try
            {
                if (IsCancellation(error))
                {
                    activity.SetTag("error.type", CancelledType);
                    activity.SetTag("launchdarkly.run.cancelled", true);
                }
                else
                {
                    activity.SetTag("error.type", error.GetType().Name);
                }

                if (StatusCode(error) is int status)
                {
                    activity.SetTag("http.response.status_code", status);
                }
            }
            catch (Exception e)
            {
                SdkLog.Logger.Debug("Could not label a failed span: {0}", e.Message);
            }
        }

        /// <summary>
        /// Marks a span that a cancellation ended without an exception. Never throws.
        /// </summary>
        /// <param name="activity">The span.</param>
        /// <param name="abandoned">Whether the caller stopped reading a stream, which adds <c>launchdarkly.stream.abandoned</c>.</param>
        internal static void RecordCancelled(Activity? activity, bool abandoned)
        {
            if (activity == null)
            {
                return;
            }

            try
            {
                activity.SetStatus(ActivityStatusCode.Error, abandoned ? "The stream was abandoned." : "The run was cancelled.");
                activity.SetTag("error.type", CancelledType);
                activity.SetTag("launchdarkly.run.cancelled", true);
                if (abandoned)
                {
                    activity.SetTag("launchdarkly.stream.abandoned", true);
                }
            }
            catch (Exception e)
            {
                SdkLog.Logger.Debug("Could not label a cancelled span: {0}", e.Message);
            }
        }

        /// <summary>
        /// The HTTP status of <paramref name="error"/> or an exception inside it, or <see langword="null"/>:
        /// a public <c>StatusCode</c> or <c>Status</c> property holding an <see cref="int"/> or an
        /// <see cref="System.Net.HttpStatusCode"/>, as on <see cref="System.Net.Http.HttpRequestException"/> (.NET 5
        /// and later), the OpenAI SDK's <c>ClientResultException</c> and Azure's <c>RequestFailedException</c>.
        /// The core package references no provider SDK, so the property is read by name.
        /// </summary>
        internal static int? StatusCode(Exception error)
        {
            var current = error;
            for (var depth = 0; current != null && depth < 4; depth++, current = current.InnerException)
            {
                foreach (var name in new[] { "StatusCode", "Status" })
                {
                    try
                    {
                        var value = current.GetType().GetProperty(name)?.GetValue(current);
                        int? status = value switch
                        {
                            int i => i,
                            System.Net.HttpStatusCode code => (int)code,
                            _ => null,
                        };
                        if (status is int s && s >= 100 && s <= 599)
                        {
                            return s;
                        }
                    }
                    catch (Exception)
                    {
                        // A property that throws has no status to give.
                    }
                }
            }

            return null;
        }
    }
}
