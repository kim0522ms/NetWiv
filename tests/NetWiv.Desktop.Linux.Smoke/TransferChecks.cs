using System.Globalization;
using System.Runtime.CompilerServices;
using NetWiv.Desktop;

internal sealed class TransferChecks
{
    private readonly TaskCompletionSource creditFull = NewSignal(), creditClosed = NewSignal(), binaryClosed = NewSignal(), uploadPaused = NewSignal(), uploadClosed = NewSignal(), navigationClosed = NewSignal();
    internal readonly TaskCompletionSource NavigationStarted = NewSignal();
    private int produced, cancelledBinaryRead;
    private CancellationToken navigationToken, uploadToken;
    internal TransferChecks(DesktopApplicationBuilder builder)
    {
        DuplexChecks.Register(builder, SmokeJson.Default.String);
        builder.Endpoints.AddStream("transfer-items", SmokeJson.Default.String, SmokeJson.Default.String, Items);
        builder.Endpoints.AddBinary("transfer-bytes", SmokeJson.Default.String, (value, _, _) =>
            ValueTask.FromResult<Stream>(new PatternStream(value == "empty" ? 0 : value == "cancel" ? 4 * 1024 * 1024 : 196625,
                value == "cancel" ? count => Interlocked.Add(ref cancelledBinaryRead, count) : null, value == "cancel" ? () => binaryClosed.TrySetResult() : null)));
        builder.Endpoints.AddUpload("transfer-upload", SmokeJson.Default.String, SmokeJson.Default.String, async (value, body, _, cancellation) =>
        {
            var buffer = new byte[8192]; var count = 0;
            if (value == "cancel")
            {
                uploadToken = cancellation;
                try
                {
                    if (await body.ReadAsync(buffer.AsMemory(0, 1), cancellation) != 1) throw new InvalidOperationException("The upload did not supply its first byte.");
                    uploadPaused.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellation);
                }
                finally { uploadClosed.TrySetResult(); }
            }
            int read;
            while ((read = await body.ReadAsync(buffer, cancellation)) != 0)
            {
                for (var index = 0; index < read; index++) if (buffer[index] != (byte)(count + index)) throw new InvalidOperationException("Uploaded bytes changed.");
                count += read;
            }
            if (count.ToString(CultureInfo.InvariantCulture) != value) throw new InvalidOperationException("The upload length changed.");
            return count.ToString(CultureInfo.InvariantCulture);
        });
        builder.Endpoints.Add("transfer-check", SmokeJson.Default.String, SmokeJson.Default.String, async (value, _, _) =>
        {
            switch (value)
            {
                case "paused":
                    await creditFull.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if (Volatile.Read(ref produced) != 2) throw new InvalidOperationException("An unconsumed native stream exceeded two credits.");
                    break;
                case "items-closed":
                    await creditClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if (Volatile.Read(ref produced) > 3) throw new InvalidOperationException("The producer exceeded two initial credits and one consumed item.");
                    break;
                case "binary-closed":
                    await binaryClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if (Volatile.Read(ref cancelledBinaryRead) is <= 0 or > 2 * 48 * 1024) throw new InvalidOperationException("A cancelled binary stream exceeded its available credits.");
                    break;
                case "upload-paused": await uploadPaused.Task.WaitAsync(TimeSpan.FromSeconds(5)); break;
                case "upload-closed":
                    await uploadClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if (!uploadToken.IsCancellationRequested) throw new InvalidOperationException("A browser upload abort did not cancel its native producer.");
                    break;
                default: throw new InvalidOperationException("Unknown transfer assertion.");
            }
            return "ok";
        });
        foreach (var endpoint in new[] { "transfer-items", "transfer-bytes", "transfer-upload", "transfer-check" }) builder.Permissions.AllowLocal(endpoint);
    }
    private async IAsyncEnumerable<string> Items(string mode, EndpointContext _, [EnumeratorCancellation] CancellationToken cancellation)
    {
        try
        {
            for (var index = 0; index < (mode == "finite" ? 5 : 32); index++)
            {
                cancellation.ThrowIfCancellationRequested();
                if (mode == "paused" && Interlocked.Increment(ref produced) == 2) creditFull.TrySetResult();
                if (mode == "navigation")
                {
                    navigationToken = cancellation; NavigationStarted.TrySetResult();
                    if (index != 0) await Task.Delay(Timeout.Infinite, cancellation);
                }
                yield return "item" + index.ToString(CultureInfo.InvariantCulture) + " 한국어";
                await Task.Yield();
            }
        }
        finally
        {
            if (mode == "paused") creditClosed.TrySetResult();
            if (mode == "navigation") navigationClosed.TrySetResult();
        }
    }
    internal async Task VerifyNavigationAsync()
    {
        await navigationClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!navigationToken.IsCancellationRequested) throw new InvalidOperationException("Navigation retained a native stream's document lifetime.");
        Console.WriteLine("PASS: actual SDK stream credits/order/cancel, empty/large binary/upload bytes and navigation revocation");
    }
    private sealed class PatternStream(int length, Action<int>? read, Action? closed) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, length - position);
            for (var index = 0; index < count; index++) buffer[index] = (byte)(position + index);
            position += count; read?.Invoke(count); return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(Read(buffer.Span)); }
        protected override void Dispose(bool disposing) { if (disposing) closed?.Invoke(); base.Dispose(disposing); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal const string Script = DuplexChecks.Script + """
        import {defineEndpoint,defineStreamEndpoint,defineBinaryEndpoint,defineUploadEndpoint} from '/netwiv-desktop.js';
        export async function runTransferChecks(client) {
          const check = value => client.invoke(defineEndpoint('transfer-check'),value);
          await duplexChecks(client);
          const items = defineStreamEndpoint('transfer-items'), binary = defineBinaryEndpoint('transfer-bytes'), upload = defineUploadEndpoint('transfer-upload');
          const values=[];for await(const value of client.stream(items,'finite',{bufferSize:2}))values.push(value);
          if(values.join('|')!==Array.from({length:5},(_,i)=>`item${i} 한국어`).join('|'))throw Error('native JSON stream order');
          const paused=client.stream(items,'paused',{bufferSize:2});await check('paused');
          if((await paused.next()).value!=='item0 한국어')throw Error('native paused stream');await paused.return();await check('items-closed');
          for(const [argument,length] of [['empty',0],['large',196625]]){
            let count=0;for await(const bytes of client.binary(binary,argument,{bufferSize:2})){
              for(const byte of bytes){if(byte!==(count&255))throw Error('native binary fidelity');count++;}
            }if(count!==length)throw Error('native binary length');
          }
          const cancel=client.binary(binary,'cancel',{bufferSize:1});if((await cancel.next()).value.length!==49152)throw Error('native binary chunk');
          await cancel.return();await check('binary-closed');
          for(const length of [0,196625]){
            const source=(function*(){for(let start=0;start<length;start+=70001){const bytes=new Uint8Array(Math.min(70001,length-start));for(let i=0;i<bytes.length;i++)bytes[i]=(start+i)&255;yield bytes;}})();
            if(await client.upload(upload,String(length),source)!==String(length))throw Error('native upload result');
          }
          const abort=new AbortController();let pulls=0,closed=false;
          const source=(async function*(){try{while(true){pulls++;yield new Uint8Array(49152);}}finally{closed=true;}})();
          const uploading=client.upload(upload,'cancel',source,{signal:abort.signal});await check('upload-paused');
          if(pulls!==1)throw Error('native upload exceeded one unread credit');abort.abort();
          try{await uploading;throw Error('native upload abort accepted');}catch(error){if(error.code!=='cancelled')throw error;}
          await check('upload-closed');if(!closed)throw Error('native upload source not closed');
          const navigation=client.stream(items,'navigation',{bufferSize:1});if((await navigation.next()).value!=='item0 한국어')throw Error('native navigation stream');
          void navigation.next().catch(()=>{});
        }
        """;
}
