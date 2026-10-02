using System.Text.Json.Nodes;
using ChromeIsolator.Automation;
using System.Text;
Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
await using var broker=new AutomationBroker((op,p)=>{
    if(op=="profile.list"){
        var count=int.Parse(Environment.GetEnvironmentVariable("TEST_PROFILE_COUNT")??"1");var offset=p.I("offset");var limit=p.I("limit")==0?40:p.I("limit");var selected=Enumerable.Range(0,count).Skip(offset).Take(limit).Select(index=>Json.Obj(("profile",index==0?"test":"dummy"+index),("name",string.Concat(Enumerable.Repeat("Fixture environment ",8))),("running",true),("port",int.Parse(Environment.GetEnvironmentVariable("TEST_CDP_PORT")??"0")),("generation","test-generation"))).ToArray();return Task.FromResult<JsonNode>(Json.Obj(("profiles",Json.Arr(selected)),("total",count),("offset",offset),("nextOffset",offset+selected.Length<count?(object)(offset+selected.Length):null)));
    }
    if(p.S("profile")!="test")throw new AutomationException("profile_not_found","test");
    return Task.FromResult<JsonNode>(Json.Obj(("profile","test"),("port",int.Parse(Environment.GetEnvironmentVariable("TEST_CDP_PORT")??"0")),("generation","test-generation")));
});
await using var server=new AutomationServer(broker.Handle);if(OperatingSystem.IsWindows())server.Start();
while(await Console.In.ReadLineAsync() is { } line){try{Console.WriteLine((await broker.Handle(JsonNode.Parse(line)!)).Text());}catch(Exception e){Console.WriteLine(Json.Failure(e).Text());}await Console.Out.FlushAsync();}
