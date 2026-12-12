namespace NetWiv.Desktop.MacOS;

internal static class NativeBinaryBootstrap
{
    internal const string Script = """
        (root=>{
          const handler=root.webkit.messageHandlers.netwiv_binary;
          const post=handler.postMessage,then=Promise.prototype.then,apply=Reflect.apply;
          const parse=JSON.parse,stringify=JSON.stringify,create=Object.create;
          const challenge='__NETWIV_BINARY_CHALLENGE__';
          let serial=0,permittedEpoch,boundEpoch;
          Object.defineProperty(root,'__NETWIV_PREPARE_BINARY__',{value:(epoch,proof)=>{
            if(proof!==challenge||epoch===permittedEpoch)return;
            serial++;permittedEpoch=epoch;boundEpoch=undefined;
          }});
          Object.defineProperty(root,'__NETWIV_BIND_BINARY_RECEIVER__',{value:(receive,epoch)=>{
            if(epoch!==permittedEpoch||boundEpoch===epoch||typeof receive!=='function')return;
            boundEpoch=epoch;
            const binding=++serial,nonce=root.__NETWIV_DOCUMENT_NONCE__;
            let capability;
            const send=(op,slot,ticket,ack)=>{
              const message=create(null);message.op=op;message.nonce=nonce;message.epoch=epoch;
              if(capability)message.capability=capability;
              if(op==='hello')message.challenge=challenge;
              if(slot!==undefined)message.slot=slot;
              if(ticket!==undefined)message.ticket=ticket;
              if(ack!==undefined)message.ack=ack;
              return apply(post,handler,[stringify(message)]);
            };
            const observe=(promise,success,failure)=>apply(then,promise,[success,failure]);
            const pull=(slot,ticket)=>{
              if(binding!==serial)return;
              observe(send('pull',slot,ticket),wire=>{
                if(binding!==serial)return;
                let frame;
                try{frame=parse(wire);receive(frame.payload);}
                catch{return;}
                // The native reply block is already gone. Receipt is independent
                // of application consumption and never sends stream credit.
                const next=()=>{if(binding===serial)pull(slot,frame.ticket);};
                observe(send('received',slot,undefined,frame.ack),next,next);
              },()=>{});
            };
            observe(send('hello'),wire=>{
              if(binding!==serial)return;
              let hello;try{hello=parse(wire);}catch{return;}
              capability=hello.capability;
              for(let slot=0;slot<2;slot++)if(typeof hello.tickets[slot]==='string')pull(slot,hello.tickets[slot]);
            },()=>{});
          }});
          root.addEventListener('pagehide',()=>{serial++;},{once:true});
        })(this);
        """;
}
