using System.Diagnostics;
using OpenTelemetry;

namespace Accordry.Api.Telemetry;

// ASP.NET Core may enrich the span after middleware has returned. Restrict fields just before export.
internal sealed class RequestTraceProcessor : BaseProcessor<Activity>
{
    public override void OnEnd(Activity data)
    {
        string method = ApiTelemetry.NormaliseMethod(data.GetTagItem("http.request.method") as string);
        data.DisplayName = data.GetTagItem("http.route") is string route ? $"{method} {route}" : method;
        data.SetTag("http.request.method", method);
        data.TraceStateString = null;
        data.SetStatus(data.Status);

        foreach (string key in data.TagObjects.Select(pair => pair.Key).ToArray())
        {
            if (key is not ("http.request.method" or "http.route" or "http.response.status_code"))
            {
                data.SetTag(key, null);
            }
        }
    }
}
