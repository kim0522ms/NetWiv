using System.Text.Json;
using NetWiv.Desktop;

internal static class PresetScenarios
{
    private static readonly List<(string Endpoint,string Json,JsonElement? Expected)> cases=PresetCases.Build().Concat(TaggedNumberCases.Build()).Concat(InheritedInitCases.Build()).Concat(ConstructorPropertyCases.Build()).ToList();
    public static int Results=>cases.Count;
    public static void Permit(EndpointPermissions permissions) { foreach(var item in cases) permissions.AllowLocal(item.Endpoint); }
    public static void Enqueue(Action<string,string,string> send) { for(var i=0;i<cases.Count;i++) send("preset-case-"+i,cases[i].Endpoint,cases[i].Json); }
    public static void Verify(Func<string,JsonElement> value,Func<string,bool> failed)
    {
        for(var i=0;i<cases.Count;i++)
            if(cases[i].Expected is {} expected) ReadOnlyCases.AssertEquivalent(value("preset-case-"+i),expected,cases[i].Endpoint);
            else if(!failed("preset-case-"+i)) throw new Exception("Expected preset oracle rejection: "+cases[i].Endpoint);
        InheritedInitCases.VerifyConstructorCounts();
    }
    public static string Fixtures(Func<string,JsonElement> value) => "["+string.Join(",",cases.Select((item,index)=>(item,index)).Where(entry=>entry.item.Expected is not null).Select(entry=>
        "{\"endpoint\":\""+entry.item.Endpoint+"\",\"input\":"+entry.item.Json+",\"output\":"+value("preset-case-"+entry.index).GetRawText()+"}"))+ "]";
}
