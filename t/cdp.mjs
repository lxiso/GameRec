import fs from 'fs';
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
try{
 const list=await (await fetch('http://127.0.0.1:9222/json')).json(); console.log('pages',list.map(p=>p.type+' '+p.url.replace(/token=[^&#]*/,'token=...')));
 const ws=new WebSocket(list.find(p=>p.type==='page').webSocketDebuggerUrl); await new Promise((r,j)=>{ws.onopen=r;ws.onerror=j});
 let n=0;const w={};ws.onmessage=m=>{const d=JSON.parse(m.data);if(d.id)w[d.id]?.(d.result??d.error);else if(d.method==='Runtime.exceptionThrown')console.log('PAGE ERROR',JSON.stringify(d.params).slice(0,500))};
 const c=(method,params={})=>new Promise(r=>{w[++n]=r;ws.send(JSON.stringify({id:n,method,params}))});
 const ev=async e=>(await c('Runtime.evaluate',{expression:e,awaitPromise:true,returnByValue:true}))?.result?.value;
 const shot=async f=>{const s=await c('Page.captureScreenshot',{format:'png'});fs.writeFileSync('C:/out/'+f+'.png',Buffer.from(s.data,'base64'));console.log('--',f,'\n'+await ev('document.body.innerText'))};
 await c('Runtime.enable'); await shot('p-home');
 for(const p of ['General','Storage','Capture','About']){await ev(`location.hash='/settings/${p}'`);await sleep(1500);await shot('p-'+p)}
 await ev(`location.hash='/settings/General'`);await sleep(1000);
 const r=await c('Runtime.evaluate',{expression:`(()=>{const b=[...document.querySelectorAll('button')].find(b=>/Check for Updates/i.test(b.innerText));b?.click();return !!b})()`,returnByValue:true});console.log('clicked',r.result.value);
 await sleep(400);await shot('p-checking');await sleep(4000);await shot('p-checked');
 process.exit(0);
}catch(e){console.log('cdp failed',e?.message??e);process.exit(0)}
