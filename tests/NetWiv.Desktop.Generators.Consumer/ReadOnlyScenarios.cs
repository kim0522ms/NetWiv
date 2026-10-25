using System.Text.Json;
using NetWiv.Desktop;

internal static class ReadOnlyScenarios
{
    public const int Results=ReadOnlyCases.Count;
    private static readonly List<(string Endpoint,string Json,JsonElement? Expected)> cases=ReadOnlyCases.Build();
    public static void Permit(EndpointPermissions permissions) { foreach(var item in cases) permissions.AllowLocal(item.Endpoint); }
    public static void Enqueue(Action<string,string,string> send) { for(var i=0;i<cases.Count;i++) send("readonly-case-"+i,cases[i].Endpoint,cases[i].Json); }
    public static void Verify(Func<string,JsonElement> value)
    {
        for(var i=0;i<cases.Count;i++) ReadOnlyCases.AssertEquivalent(value("readonly-case-"+i),cases[i].Expected!.Value,cases[i].Endpoint);
    }
    public static string Fixtures(Func<string,JsonElement> value) => "["+string.Join(",",cases.Select((item,index)=>
        "{\"endpoint\":\""+item.Endpoint+"\",\"input\":"+item.Json+",\"output\":"+value("readonly-case-"+index).GetRawText()+"}"))+ "]";
}
