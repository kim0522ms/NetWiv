using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using NetWiv.Desktop;
using NetWiv.Desktop.Generated;

if (typeof(JsonSerializer).Assembly.GetName().Version?.Major != 8) throw new Exception("This oracle must use the framework JSON 8 assembly.");
var cases = new List<(string Endpoint,string Json,JsonElement? Expected)>();
const string input = """{"regular":1,"read":"2","write":3,"both":"4","named":"NaN","all":"Infinity","exact":9223372036854775807,"list":["2",null,3],"map":{"amount":"1.25"},"nested":{"value":5},"child":{"value":6},"derived":{"base":7,"own":8}}""";
void Add<T>(string endpoint,string json,JsonTypeInfo<T> info)
{
    JsonElement? expected;
    try { var parsed=JsonSerializer.Deserialize(json,info); expected=JsonSerializer.SerializeToElement<T>(parsed!,info); }
    catch (Exception error) when (error is JsonException or ArgumentException) { expected=null; }
    cases.Add((endpoint,json,expected));
}
Add("number0",input,Number0.Default.NumericEnvelope);
Add("float0","\"NaN\"",Number0.Default.Double);
Add("float0","\"42.5\"",Number0.Default.Double);
Add("float0","""1.25""",Number0.Default.Double);
Add("number1",input,Number1.Default.NumericEnvelope);
Add("float1","\"NaN\"",Number1.Default.Double);
Add("float1","\"42.5\"",Number1.Default.Double);
Add("float1","""1.25""",Number1.Default.Double);
Add("number2",input,Number2.Default.NumericEnvelope);
Add("float2","\"NaN\"",Number2.Default.Double);
Add("float2","\"42.5\"",Number2.Default.Double);
Add("float2","""1.25""",Number2.Default.Double);
Add("number3",input,Number3.Default.NumericEnvelope);
Add("float3","\"NaN\"",Number3.Default.Double);
Add("float3","\"42.5\"",Number3.Default.Double);
Add("float3","""1.25""",Number3.Default.Double);
Add("number4",input,Number4.Default.NumericEnvelope);
Add("float4","\"NaN\"",Number4.Default.Double);
Add("float4","\"42.5\"",Number4.Default.Double);
Add("float4","""1.25""",Number4.Default.Double);
Add("number5",input,Number5.Default.NumericEnvelope);
Add("float5","\"NaN\"",Number5.Default.Double);
Add("float5","\"42.5\"",Number5.Default.Double);
Add("float5","""1.25""",Number5.Default.Double);
Add("number6",input,Number6.Default.NumericEnvelope);
Add("float6","\"NaN\"",Number6.Default.Double);
Add("float6","\"42.5\"",Number6.Default.Double);
Add("float6","""1.25""",Number6.Default.Double);
Add("number7",input,Number7.Default.NumericEnvelope);
Add("float7","\"NaN\"",Number7.Default.Double);
Add("float7","\"42.5\"",Number7.Default.Double);
Add("float7","""1.25""",Number7.Default.Double);
Add("enum-named","""{"default":"fIrSt","member":2,"flags":"One, Two","attributed":"b","optional":null}""",EnumNamed.Default.EnumEnvelope);
Add("enum-named","""{"default":99,"member":"1","flags":7,"attributed":18,"optional":"Second"}""",EnumNamed.Default.EnumEnvelope);
Add("enum-numeric","""{"default":2,"member":"second","flags":3,"attributed":"A","optional":null}""",EnumNumeric.Default.EnumEnvelope);
Add("enum-numeric","""{"default":"First","member":1,"flags":0,"attributed":1,"optional":null}""",EnumNumeric.Default.EnumEnvelope);
Add("number0",input.Replace("\"read\":\"2\"","\"read\":\"not-a-number\"",StringComparison.Ordinal),Number0.Default.NumericEnvelope);
const string widths = """{"byte":"255","signed":"-128","short":"-32768","uShort":"65535","int":"-2147483648","uInt":"4294967295","long":"-9223372036854775808","uLong":"18446744073709551615","decimal":"79228162514264337593543950335","float":"1.25","double":"-2.5"}""";
Add("widths",widths,Widths.Default.NumericWidths);
Add("widths",widths.Replace("255","256",StringComparison.Ordinal),Widths.Default.NumericWidths);
Add("widths",widths.Replace("-2147483648","1.5",StringComparison.Ordinal),Widths.Default.NumericWidths);
const string containers = """{"direct":"A","array":["a","B"],"list":["B"],"map":{"first":"a"},"nullable":[null,"B"],"optional":"A","plain":[1,2],"set":[null,"A","A"],"nullableArray":[null,"B"]}""";
Add("enum-containers-numeric",containers,EnumNumeric.Default.EnumContainers);
Add("enum-containers-named",containers.Replace("[1,2]","[\"First\",\"Second\"]",StringComparison.Ordinal),EnumNamed.Default.EnumContainers);
Add("enum-containers-numeric",containers.Replace("[\"a\",\"B\"]","[99,\"B\"]",StringComparison.Ordinal),EnumNumeric.Default.EnumContainers);
Add("enum-containers-numeric",containers.Replace("[\"B\"]","[\"not-a-name\"]",StringComparison.Ordinal),EnumNumeric.Default.EnumContainers);
cases.AddRange(ReadOnlyCases.Build());
cases.AddRange(PresetCases.Build());
cases.AddRange(TaggedNumberCases.Build());
cases.AddRange(InheritedInitCases.Build());
cases.AddRange(ConstructorPropertyCases.Build());
cases.AddRange(ExtendedWireCases.Build());
var backend=new TestBackend(cases.Count);
var builder=DesktopApplication.CreateBuilder(backend);
DesktopEndpoints.Register(builder.Endpoints);
foreach(var endpoint in cases.Select(item=>item.Endpoint).Distinct(StringComparer.Ordinal)) builder.Permissions.AllowLocal(endpoint);
using var application=builder.Build();
application.Run(async session => { await session.CreateWindowAsync(new WindowOptions()); for(var index=0;index<cases.Count;index++) backend.Send(index.ToString(),cases[index].Endpoint,cases[index].Json); });
if(backend.Results.Count!=cases.Count) throw new Exception("Missing numeric/enum replies: " + backend.Results.Count + "/" + cases.Count + "; absent=" + string.Join(",", Enumerable.Range(0,cases.Count).Where(index=>!backend.Results.Any(script=>script.Contains("\"id\":\""+index+"\"",StringComparison.Ordinal)))));
for(var index=0;index<cases.Count;index++)
{
    var script=backend.Results.Single(item=>item.Contains("\"id\":\""+index+"\"",StringComparison.Ordinal));
    const string marker="?.receive(";
    using var document=JsonDocument.Parse(script[(script.IndexOf(marker,StringComparison.Ordinal)+marker.Length)..^3]);
    var result=document.RootElement;
    if(cases[index].Expected is { } expected)
    {
        if(!result.GetProperty("ok").GetBoolean()) throw new Exception("Unexpected error: "+cases[index].Endpoint+": "+result.GetRawText());
        Compare(result.GetProperty("value"),expected,cases[index].Endpoint);
    }
    else if(result.GetProperty("ok").GetBoolean()) throw new Exception("Expected oracle rejection: "+cases[index].Endpoint);
}
InheritedInitCases.VerifyConstructorCounts();
if(args is ["--print-contract-fixtures"]) {
    var data = new List<string>();
    for(var index=0;index<cases.Count;index++) if(cases[index].Expected is not null) {
        var script=backend.Results.Single(item=>item.Contains("\"id\":\""+index+"\"",StringComparison.Ordinal));
        const string marker="?.receive(";
        using var document=JsonDocument.Parse(script[(script.IndexOf(marker,StringComparison.Ordinal)+marker.Length)..^3]);
        data.Add("{\"endpoint\":\""+cases[index].Endpoint+"\",\"input\":"+cases[index].Json+",\"output\":"+document.RootElement.GetProperty("value").GetRawText()+"}");
    }
    Console.WriteLine("["+string.Join(",",data)+"]");
}
Console.WriteLine("PASS "+cases.Count+" framework .NET8 static JSON wire cases (reflection disabled; independent init defaults verified)");
void Compare(JsonElement actual,JsonElement expected,string endpoint)
{
    if(actual.ValueKind!=expected.ValueKind) throw new Exception(endpoint+" kind mismatch: actual="+actual.GetRawText()+", oracle="+expected.GetRawText());
    if(actual.ValueKind==JsonValueKind.Object)
    {
        if(actual.EnumerateObject().Count()!=expected.EnumerateObject().Count()) throw new Exception(endpoint+" member count mismatch: actual="+actual.GetRawText()+", oracle="+expected.GetRawText());
        foreach(var property in expected.EnumerateObject()) Compare(actual.GetProperty(property.Name),property.Value,endpoint+"."+property.Name);
    }
    else if(actual.ValueKind==JsonValueKind.Array)
    { if(actual.GetArrayLength()!=expected.GetArrayLength()) throw new Exception(endpoint+" item count mismatch"); for(var i=0;i<actual.GetArrayLength();i++) Compare(actual[i],expected[i],endpoint); }
    else if(actual.GetRawText()!=expected.GetRawText()) throw new Exception(endpoint+" value mismatch: actual="+actual.GetRawText()+", oracle="+expected.GetRawText());
}

internal sealed class TestBackend(int expected) : IDesktopBackend, IWindowHost, IWebViewHost
{
    private static readonly Uri Origin = new("https://netwiv.localhost/");
    private WebViewCallbacks callbacks = null!;
    private DocumentActivation activation = null!;
    private bool stop;
    public List<string> Results { get; } = [];
    public IWebViewHost WebView => this;
    public void Run(DesktopBackendContext context)
    {
        var dispatcher = new QueuedUiDispatcher(() => { });
        context.Start(dispatcher, Origin);
        var timeout = Stopwatch.StartNew();
        while (!stop && timeout.Elapsed < TimeSpan.FromSeconds(10))
        {
            dispatcher.Drain();
            if (Results.Count == expected) break;
            Thread.Sleep(1);
        }
        context.Stopping();
        dispatcher.Stop();
        context.Stopped();
    }
    public void Send(string id, string endpoint, string args, string type = "invoke") => callbacks.MessageReceived(new(
        "{\"version\":1,\"type\":\"" + type + "\",\"id\":\"" + id + "\",\"endpoint\":\"" + endpoint + "\",\"args\":" + args +
        ",\"credits\":32,\"epoch\":\"" + activation.Epoch + "\",\"capability\":\"" + activation.Capability + "\"}", Origin, NativeFrameKind.MainFrame));
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks value, CancellationToken beforeAdmission = default)
    { callbacks = value; activation = value.CommitDocument(Origin, "test-document"); return ValueTask.FromResult<IWindowHost>(this); }
    public void RequestStop() => stop = true;
    public ValueTask EvaluateAsync(string script)
    {
        if (script.Contains("\"type\":\"result\"", StringComparison.Ordinal)) Results.Add(script);
        return ValueTask.CompletedTask;
    }
    public ValueTask EvaluateDocumentAsync(string expectedDocumentNonce, string script) => EvaluateAsync(script);
    public ValueTask NavigateAsync(Uri destination) => ValueTask.CompletedTask;
    public ValueTask CloseAsync() => ValueTask.CompletedTask;
    public ValueTask FocusAsync() => ValueTask.CompletedTask;
    public ValueTask SetBoundsAsync(int width, int height) => ValueTask.CompletedTask;
    public ValueTask SetTitleAsync(string title) => ValueTask.CompletedTask;
    public ValueTask ShowAsync() => ValueTask.CompletedTask;
}
