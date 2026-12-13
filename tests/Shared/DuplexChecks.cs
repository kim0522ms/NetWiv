using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using NetWiv.Desktop;

internal static class DuplexChecks
{
    internal static void Register(DesktopApplicationBuilder builder, JsonTypeInfo<string> text)
    {
        builder.Endpoints.AddUploadStream("duplex-items", text, text, Items);
        builder.Endpoints.AddUploadBinary("duplex-bytes", text, (_, body, _, _) => ValueTask.FromResult(body));
        builder.Permissions.AllowLocal("duplex-items");
        builder.Permissions.AllowLocal("duplex-bytes");
    }

    private static async IAsyncEnumerable<string> Items(string mode, Stream body, EndpointContext context,
        [EnumeratorCancellation] CancellationToken token)
    {
        byte[] value = new byte[1];
        while (await body.ReadAsync(value, token) != 0)
        {
            yield return value[0].ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (mode == "early") yield break;
        }
    }

    internal const string Script = """
        import {defineUploadStreamEndpoint,defineUploadBinaryEndpoint} from '/netwiv-desktop.js';
        async function duplexChecks(client){
          const items=defineUploadStreamEndpoint('duplex-items'),echo=defineUploadBinaryEndpoint('duplex-bytes');
          let unlock;
          const resumed=new Promise(resolve=>{unlock=resolve;});
          async function* supply(){yield Uint8Array.of(7);await resumed;yield Uint8Array.of(9);}
          const stream=client.uploadStream(items,'all',supply(),{bufferSize:1});
          if((await stream.next()).value!=='7')throw Error('duplex response waited for EOF');
          unlock();
          if((await stream.next()).value!=='9'||!(await stream.next()).done)throw Error('duplex response order');
          let closed=0;
          const source={ [Symbol.asyncIterator](){ let first=true; return {
            next(){if(!first)return new Promise(()=>{});first=false;return {value:Uint8Array.of(8),done:false};},
            return(){closed++;return {done:true};}
          };}};
          for await(const item of client.uploadStream(items,'early',source,{bufferSize:1}))if(item!=='8')throw Error('early response');
          if(closed!==1)throw Error('duplex source cleanup');
          const cancel=client.uploadStream(items,'all',source,{bufferSize:1});
          await cancel.next();await cancel.return();
          if(closed!==2)throw Error('duplex cancel cleanup');
          const input=Uint8Array.from({length:196625},(_,i)=>i%251);
          let count=0;
          for await(const chunk of client.uploadBinary(echo,'echo',input,{bufferSize:1})){
            if(chunk.length>49152||chunk.some((byte,i)=>byte!==input[count+i]))throw Error('duplex echo bytes');
            count+=chunk.length;
          }
          if(count!==input.length)throw Error('duplex echo length');
        }

        """;
}
