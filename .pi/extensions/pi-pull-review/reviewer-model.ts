import {readFile} from 'node:fs/promises';
import {join} from 'node:path';
import type {ExtensionAPI} from '@earendil-works/pi-coding-agent';

type Thinking = ReturnType<ExtensionAPI['getThinkingLevel']>;
export interface ModelPin {provider:string; model:string; thinkingLevel?:Thinking}
const levels:ReadonlySet<string> = new Set(['off','minimal','low','medium','high','xhigh','max']);

// Resolve in the parent before switching. The session stores the resolved entry, not a role
// name: editing the config or reloading resources cannot change an in-progress review.
export async function reviewerModel(cwd:string, skill:string):Promise<ModelPin|undefined> {
  const role=skill.split('/').at(-2)!;
  let configured=false;
  for(const name of ['skill-models.local.json','skill-models.json']) {
    let raw:string;
    try {raw=await readFile(join(cwd,'.pi',name),'utf8');}
    catch(e) {if ((e as NodeJS.ErrnoException).code==='ENOENT') continue; throw e;}
    configured=true;
    const config=JSON.parse(raw);
    if(!config || typeof config!=='object' || Array.isArray(config)) throw Error(`Invalid .pi/${name}`);
    // gabCode stores roles under `skills`; retain flat mappings for portable/local overrides.
    const nested=config.skills;
    if(nested!==undefined && (!nested || typeof nested!=='object' || Array.isArray(nested))) throw Error(`Invalid skills in .pi/${name}`);
    const hasNested=nested!==undefined && Object.hasOwn(nested,role);
    if(!hasNested && !Object.hasOwn(config,role)) continue;
    const m=hasNested ? nested[role] : config[role];
    const thinkingLevel=m && Object.hasOwn(m,'thinkingLevel') ? m.thinkingLevel : m?.thinking;
    if(typeof m?.provider!=='string'||!m.provider.trim()||typeof m.model!=='string'||!m.model.trim()||
        (thinkingLevel!==undefined && !levels.has(thinkingLevel))) throw Error(`Invalid reviewer mapping: ${role} in .pi/${name}`);
    return {provider:m.provider,model:m.model,thinkingLevel};
  }
  if(configured) throw Error(`Explicit reviewer mapping required for ${role}; not using the default model.`);
  return undefined;
}
