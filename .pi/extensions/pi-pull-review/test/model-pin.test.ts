import test from 'node:test';
import assert from 'node:assert/strict';
import {mkdir, mkdtemp, rm, writeFile} from 'node:fs/promises';
import {join} from 'node:path';
import {tmpdir} from 'node:os';
import {fileURLToPath} from 'node:url';
import {discoverAndLoadExtensions,type ExtensionAPI,type ExtensionToolContext} from '@earendil-works/pi-coding-agent';
import {reviewerModel} from '../reviewer-model.ts';

test('review route is snapshotted from role overrides; default alone cannot pin a reviewer',async t=>{
  const cwd=await mkdtemp(join(tmpdir(),'route-')); t.after(()=>rm(cwd,{recursive:true,force:true}));
  const skill='.agents/skills/review-agent/SKILL.md', dir=join(cwd,'.pi'); await mkdir(dir);
  const resolve=()=>reviewerModel(cwd,skill);
  assert.equal(await resolve(),undefined); // standalone, no routing configured
  const base={provider:'shared',model:'general',thinkingLevel:'medium'};
  await writeFile(join(dir,'skill-models.json'),JSON.stringify({default:base}));
  await assert.rejects(resolve(),/Explicit reviewer mapping/);
  await writeFile(join(dir,'skill-models.json'),JSON.stringify({'review-agent':base}));
  await writeFile(join(dir,'skill-models.local.json'),JSON.stringify({default:base}));
  assert.deepEqual(await resolve(),base);
  const override={provider:'local',model:'special',thinkingLevel:'high'};
  await writeFile(join(dir,'skill-models.local.json'),JSON.stringify({'review-agent':override}));
  assert.deepEqual(await resolve(),override);
});

test('gabCode reviewer resolves its nested skill route and thinking, not a prompt or default',async t=>{
  const cwd=await mkdtemp(join(tmpdir(),'gabcode-route-'));t.after(()=>rm(cwd,{recursive:true,force:true}));
  const dir=join(cwd,'.pi');await mkdir(dir);
  const skill='.agents/skills/review-agent/SKILL.md';
  const route={provider:'shared',model:'reviewer',thinking:'high'};
  await writeFile(join(dir,'skill-models.json'),JSON.stringify({prompts:{'review-agent':{...route,model:'not-this'}},skills:{'review-agent':route}}));
  assert.deepEqual(await reviewerModel(cwd,skill),{provider:'shared',model:'reviewer',thinkingLevel:'high'});
  const local=join(dir,'skill-models.local.json');
  await writeFile(local,JSON.stringify({skills:{'review-agent':{...route,model:'override',thinking:'low'}}}));
  assert.deepEqual(await reviewerModel(cwd,skill),{provider:'shared',model:'override',thinkingLevel:'low'});
  await writeFile(local,JSON.stringify({skills:{'review-agent':null}}));
  await assert.rejects(reviewerModel(cwd,skill),/Invalid reviewer mapping/);
});

test('gabCode router pins the first input and keeps the pin across reads, commands, and explicit routing',async t=>{
  const cwd=await mkdtemp(join(tmpdir(),'pin-'));t.after(()=>rm(cwd,{recursive:true,force:true}));
  await mkdir(join(cwd,'.pi'));
  const builder={provider:'p',model:'builder',thinking:'low'}, parent={provider:'p',model:'parent',thinking:'medium'};
  await writeFile(join(cwd,'.pi/skill-models.json'),JSON.stringify({prompts:{'pull-request':parent},skills:{builder}}));
  const data={provider:'p',model:'reviewer',thinkingLevel:'high'};
  const pin={type:'custom',customType:'skill-model-pin',data};
  let available=true, authorized=true;
  const makeContext=(entries:unknown[])=>({cwd,model:{provider:'p',id:'parent'},thinking:'medium' as ReturnType<ExtensionAPI['getThinkingLevel']>,
    modelRegistry:{find:(provider:string,id:string)=>available?{provider,id}:undefined},
    sessionManager:{getBranch:()=>entries},ui:{notify(){},setStatus(){}}});
  const origin=makeContext([]), fresh=makeContext([pin]);let ctx=origin;
  const routerPath=fileURLToPath(new URL('../../skill-model-router.ts',import.meta.url));
  const {extensions,errors,runtime}=await discoverAndLoadExtensions([routerPath],cwd,join(cwd,'unused-agent-dir'));
  assert.deepEqual(errors,[]);assert.equal(extensions.length,1);
  const router=extensions[0], activate=router.tools.get('activate_orchestration_resource')?.definition.execute;
  assert.ok(activate);
  runtime.getThinkingLevel=()=>ctx.thinking;
  runtime.setThinkingLevel=(v)=>{ctx.thinking=v;};
  runtime.setModel=async(m)=>{if(!authorized)return false;ctx.model=m;return true;};
  const emit=(n:string,e={})=>{const handler=router.handlers.get(n)?.[0];assert.ok(handler,n);return handler(e,ctx);};
  const read={toolName:'read',input:{path:'.agents/skills/builder/SKILL.md'}};
  await emit('session_start');await emit('input',{text:'/pull-request'});
  ctx=fresh;await emit('session_start');available=false;
  assert.deepEqual(await emit('input',{text:'Review this PR'}),{action:'handled'});
  available=true;authorized=false;
  assert.deepEqual(await emit('input',{text:'Review this PR'}),{action:'handled'});
  assert.equal(fresh.model.id,'parent');
  authorized=true;assert.deepEqual(await emit('input',{text:'Review this PR'}),{action:'continue'});
  assert.equal(fresh.model.id,'reviewer');assert.equal(fresh.thinking,'high');
  await emit('tool_call',read);await emit('input',{text:'/skill:builder'});
  await activate('',{resource:'builder'},undefined,undefined,ctx as unknown as ExtensionToolContext);
  assert.equal(fresh.model.id,'reviewer');assert.equal(fresh.thinking,'high');
  ctx=origin;await emit('session_start');assert.equal(origin.model.id,'parent');assert.equal(origin.thinking,'medium');
  await emit('tool_call',read);assert.equal(origin.model.id,'builder');assert.equal(origin.thinking,'low');
  await emit('input',{text:'/pull-request'});assert.equal(origin.model.id,'parent');assert.equal(origin.thinking,'medium');
});
