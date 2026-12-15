import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {EventEmitter,once} from 'node:events';
import {PassThrough} from 'node:stream';
import {spawn} from 'node:child_process';
import {session} from './field-realtime-two-pc.mjs';

test('SSH guest readiness timeout kills the child and rejects both waiters',
  {skip:process.platform==='win32'?'POSIX fake ssh fixture':false},async()=>{
    const dir=fs.mkdtempSync(path.join(os.tmpdir(),'tf-ssh-timeout-'));
    const originalPath=process.env.PATH;
    try{
      const ssh=path.join(dir,'ssh');
      fs.writeFileSync(ssh,'#!/bin/sh\nexec sleep 60\n',{mode:0o700});
      process.env.PATH=dir+path.delimiter+originalPath;
      const guest=session({ssh:'test@localhost',script:'unused'},'authority',
        {head:'a'.repeat(40),hostName:'host'},60);
      const result=await Promise.allSettled([guest.ready,guest.finish()]);
      assert.deepEqual(result.map(v=>v.status),['rejected','rejected']);
      assert.equal(result[0].reason.code,'guest_ready_timeout');
      assert.equal(result[1].reason.code,'guest_ready_timeout');
      if(guest.child.exitCode===null&&guest.child.signalCode===null)
        await once(guest.child,'close');
      assert.equal(guest.child.signalCode,'SIGTERM');
    }finally{
      process.env.PATH=originalPath;
      fs.rmSync(dir,{recursive:true,force:true});
    }
  });

test('SSH guest rejects duplicate machine identity frames before readiness',
  {skip:process.platform==='win32'?'POSIX fake ssh fixture':false},async()=>{
    const dir=fs.mkdtempSync(path.join(os.tmpdir(),'tf-ssh-duplicate-'));
    const originalPath=process.env.PATH;
    try{
      const machine=JSON.stringify({name:'guest-pc',head:'a'.repeat(40),mode:'authority'});
      fs.writeFileSync(path.join(dir,'ssh'),
        '#!/bin/sh\nprintf "%s\\n" '+JSON.stringify('TF_FIELD_MACHINE '+machine)+' '+JSON.stringify('TF_FIELD_MACHINE '+machine)+'\n',
        {mode:0o700});
      process.env.PATH=dir+path.delimiter+originalPath;
      const guest=session({ssh:'test@localhost',script:'unused'},'authority',
        {head:'a'.repeat(40),hostName:'host'},1000);
      const result=await Promise.allSettled([guest.ready,guest.finish()]);
      assert.deepEqual(result.map(v=>v.status),['rejected','rejected']);
      assert.equal(result[0].reason.code,'duplicate_guest_machine');
      assert.equal(result[1].reason.code,'duplicate_guest_machine');
    }finally{
      process.env.PATH=originalPath;
      fs.rmSync(dir,{recursive:true,force:true});
    }
  });

test("SSH Guest startup reports a known source rejection rather than a generic readiness failure",
  {skip:process.platform==="win32"?"POSIX fake ssh fixture":false},async()=>{
    const dir=fs.mkdtempSync(path.join(os.tmpdir(),"tf-ssh-source-"));
    const originalPath=process.env.PATH;
    try{
      const ssh=path.join(dir,"ssh");
      fs.writeFileSync(ssh,`#!/bin/sh
printf '%s\n' 'TF_FIELD_FINAL {"complete":false,"code":"guest_source_dirty"}'
exit 1
`,{mode:0o700});
      process.env.PATH=dir+path.delimiter+originalPath;
      const guest=session({ssh:"test@localhost",script:"unused"},"authority",
        {head:"a".repeat(40),hostName:"host"},1000);
      const result=await Promise.allSettled([guest.ready,guest.finish()]);
      for(const item of result){
        assert.equal(item.status,"rejected");
        assert.equal(item.reason.code,"guest_source_dirty");
      }
    }finally{
      process.env.PATH=originalPath;
      fs.rmSync(dir,{recursive:true,force:true});
    }
  });


for (const firstFinal of [{complete:true,evidenceFiles:[]}, false, null]) {
  test('SSH guest rejects a second final frame after '+JSON.stringify(firstFinal),
    {skip:process.platform==='win32'?'POSIX fake ssh fixture':false},async()=>{
      const dir=fs.mkdtempSync(path.join(os.tmpdir(),'tf-ssh-final-'));
      const originalPath=process.env.PATH;
      try{
        const machine=JSON.stringify({name:'guest-pc',head:'a'.repeat(40),mode:'authority'});
        const final=JSON.stringify({complete:true,evidenceFiles:[]});
        const lines=['TF_FIELD_MACHINE '+machine,'TF_FIELD_EVENT peer-ready.json',
          'TF_FIELD_FINAL '+JSON.stringify(firstFinal),'TF_FIELD_FINAL '+final];
        fs.writeFileSync(path.join(dir,'ssh'),
          '#!/bin/sh\nprintf "%s\\n" '+lines.map(JSON.stringify).join(' ')+'\n',
          {mode:0o700});
        process.env.PATH=dir+path.delimiter+originalPath;
        const guest=session({ssh:'test@localhost',script:'unused'},'authority',
          {head:'a'.repeat(40),hostName:'host'},1000);
        const result=await Promise.allSettled([guest.ready,guest.finish()]);
        assert.equal(result[0].status,'fulfilled');
        assert.equal(result[1].status,'rejected');
        assert.equal(result[1].reason.code,'duplicate_guest_final');
      }finally{
        process.env.PATH=originalPath;
        fs.rmSync(dir,{recursive:true,force:true});
      }
    });
}


test('SSH Guest final evidence must be a complete receipt for the requested scenario',
  {skip:process.platform==='win32'?'POSIX fake ssh fixture':false},async()=>{
    const dir=fs.mkdtempSync(path.join(os.tmpdir(),'tf-ssh-final-shape-'));
    const originalPath=process.env.PATH;
    const head='a'.repeat(40),mode='authority';
    const files=['peer-ready.json','peer-saw-unity.json','peer-target.json',
      'peer-saw-unity-transform-before-takeover.json','peer-applied-transform.json',
      'peer-saw-unity-transform-after-takeover.json'];
    const unexpected='unexpected-unity-transform-during-peer-lock.json';
    const good={complete:true,mode,evidenceFiles:files};
    const cases=[
      [good,undefined],
      [{...good,evidenceFiles:files.join(' ')},'guest_evidence_incomplete'],
      [{...good,evidenceFiles:{files}},'guest_evidence_incomplete'],
      [{...good,complete:'false'},'guest_peer_failed'],
      [{...good,mode:'contention'},'guest_evidence_incomplete'],
      [{...good,evidenceFiles:[...files,unexpected]},'guest_evidence_incomplete'],
    ];
    cases.push(
      [good,'guest_evidence_incomplete',files.slice(0,-1)],
      [{...good,evidenceFiles:files.slice(0,-1)},'guest_evidence_incomplete'],
      [good,'guest_event_after_final',files.slice(0,-1),files.at(-1)],
    );
    try{
      process.env.PATH=dir+path.delimiter+originalPath;
      for(const [receipt,errorCode,events=files,lateEvent] of cases){
        const machine=JSON.stringify({name:'guest-pc',head,mode});
        const lines=['TF_FIELD_MACHINE '+machine,...events.map(file=>'TF_FIELD_EVENT '+file),
          'TF_FIELD_FINAL '+JSON.stringify(receipt)];
        if(lateEvent)lines.push('TF_FIELD_EVENT '+lateEvent);
        fs.writeFileSync(path.join(dir,'ssh'),
          "#!/bin/sh\ncat <<'TF_END'\n"+lines.join('\n')+'\nTF_END\n',{mode:0o700});
        const guest=session({ssh:'test@localhost',script:'unused'},mode,{head,hostName:'host'},2000);
        const result=await Promise.allSettled([guest.ready,guest.finish()]);
        assert.equal(result[0].status,'fulfilled');
        if(errorCode){
          assert.equal(result[1].status,'rejected');
          assert.equal(result[1].reason.code,errorCode);
        }else{
          assert.deepEqual(result[1],{status:'fulfilled',value:{name:'guest-pc',events:[...files].sort()}});
        }
      }
    }finally{
      process.env.PATH=originalPath;
      fs.rmSync(dir,{recursive:true,force:true});
    }
  });

for (const finish of ["default-termination","late-close","unconfirmed-stop"]) {
  test("Guest finish deadline cannot pass with an earlier valid final receipt: "+finish,
    {skip:process.platform==="win32"&&finish!=="default-termination"?"POSIX signal behavior":false},async()=>{
      const head="a".repeat(40), mode="authority", hostName="host";
      const files=["peer-ready.json","peer-saw-unity.json","peer-target.json",
        "peer-saw-unity-transform-before-takeover.json","peer-applied-transform.json","peer-saw-unity-transform-after-takeover.json"];
      const setup=finish==="default-termination"?"":finish==="late-close"
        ?"process.on('SIGTERM',()=>setTimeout(()=>process.exit(0),12));"
        :"process.on('SIGTERM',()=>{});";
      const code=`${setup}
console.log("TF_FIELD_MACHINE "+JSON.stringify(${JSON.stringify({name:"guest",head,mode})}));
for(const name of ${JSON.stringify(files)})console.log("TF_FIELD_EVENT "+name);
console.log("TF_FIELD_FINAL "+JSON.stringify(${JSON.stringify({complete:true,mode,evidenceFiles:files})}));
setTimeout(()=>process.exit(0),6000);`;
      const observedClose=finish!=="unconfirmed-stop";
      const guest=session({ssh:"test@localhost",script:"unused"},mode,{head,hostName},3000,{
        finishTimeoutMs:25,stopTimeoutMs:observedClose?1000:70,
        spawnGuest:()=>spawn(process.execPath,["-e",code],{stdio:["pipe","pipe","pipe"],windowsHide:true}),
      });
      let exitObserved=false;
      guest.child.once("exit",()=>{exitObserved=true;});
      const closed=once(guest.child,"close");
      try{
        await guest.ready;
        const first=guest.finish();
        assert.equal(guest.finish(),first,"repeat cleanup calls share one terminal result");
        await assert.rejects(first,{code:observedClose?"guest_finish_timeout":"guest_stop_unconfirmed"});
        assert.equal(exitObserved,observedClose);
        if(!observedClose)assert.equal(guest.child.stdout.destroyed,true);
      }finally{
        if(!exitObserved){
          guest.child.ref();
          guest.child.kill("SIGKILL");
          await closed;
        }
      }
    });
}

test("Guest finish deadline owns cleanup when a readiness deadline would occur later",async t=>{
  t.mock.timers.enable({apis:["setTimeout"]});
  const child=new EventEmitter();
  child.stdin=new PassThrough();
  child.stdout=new PassThrough();
  child.stderr=new PassThrough();
  let kills=0,unrefs=0;
  child.kill=()=>{kills++;return true;};
  child.unref=()=>{unrefs++;};
  const guest=session({ssh:"test@localhost",script:"unused"},"authority",
    {head:"a".repeat(40),hostName:"host"},15,
    {finishTimeoutMs:10,stopTimeoutMs:20,spawnGuest:()=>child});
  const both=Promise.allSettled([guest.ready,guest.finish()]);
  t.mock.timers.tick(10);
  t.mock.timers.tick(5);
  assert.equal(kills,1,"later readiness deadline cannot replace finish cleanup");
  t.mock.timers.tick(15);
  const [ready,finished]=await both;
  for(const wait of [ready,finished])assert.equal(wait.reason.code,"guest_stop_unconfirmed");
  assert.equal(unrefs,1);
  assert.equal(child.stdout.destroyed,true);
});
