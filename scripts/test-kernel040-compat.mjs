import test from 'node:test';
import assert from 'node:assert/strict';
import {mkdtempSync,rmSync} from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {createRequire} from 'node:module';
import {pathToFileURL} from 'node:url';
const kernelRoot=path.resolve(process.env.KERNEL_CONTRACT_ROOT ?? '.kernel-contract');
const request=createRequire(path.join(kernelRoot,'package.json'))('supertest');
const {createKernelApp}=await import(pathToFileURL(path.join(kernelRoot,'server/app.js')).href);
const {loadPrincipals,PRINCIPALS_SETTING}=await import(pathToFileURL(path.join(kernelRoot,'server/machine-principals.js')).href);

test('Kernel0.4 grants the canonical Servitor repository to the original machine principal, once',()=>{
 const directory=mkdtempSync(path.join(os.tmpdir(),'neptune024-kernel040-'));
 const host='neptune024_fixture',token='machine-'+'m'.repeat(43),ref='volt://11111111-1111-4111-8111-111111111111/1';
 const options={dataDir:directory,defaultsDir:path.join(kernelRoot,'data/defaults'),distDir:path.join(directory,'none'),accessKey:'operator',sessionSecret:'s'.repeat(40),apiToken:'legacy-'+'l'.repeat(40),updaterMachineToken:token,updaterHostID:host,diskPath:directory,
  serviceStatusFetch:async()=>{throw Error('offline fixture');},voltClient:{async resolve(references){return {values:Object.fromEntries(references.map(reference=>[reference,{value:'https://github.com/psewdon1m-exocortex/servitor',visibility:'plain',revision:1}]))};}}};
 let app;
 const configure=()=>{app=createKernelApp(options);app.locals.kernel.store.upsertRegisterEntries([{key:'repositories.servitor.url',value:ref,description:'canonical Servitor'}],'fixture',{replace:true});};
 const resolve=()=>request(app).post('/api/v1/register/resolve').set('Authorization','Bearer '+token).send({keys:['repositories.servitor.url']});
 return (async()=>{
  try{
   configure();assert.equal((await resolve()).status,200);
   const store=app.locals.kernel.store;
   store.setSetting(PRINCIPALS_SETTING,JSON.stringify(loadPrincipals(store).map(p=>p.id==='updater_'+host?{...p,allowed_keys:p.allowed_keys.filter(k=>k!=='repositories.servitor.url')}:p)));
   store.setSetting('servitor_machine_release_grant_v1_'+host,'');app.locals.kernel.close();
   configure();assert.equal((await resolve()).status,200,'original default grant migrates');
   const updated=app.locals.kernel.store;
   updated.setSetting(PRINCIPALS_SETTING,JSON.stringify(loadPrincipals(updated).map(p=>p.id==='updater_'+host?{...p,allowed_keys:p.allowed_keys.filter(k=>k!=='repositories.servitor.url')}:p)));
   app.locals.kernel.close();configure();assert.equal((await resolve()).status,403,'later operator restriction is preserved');
  }finally{app?.locals.kernel.close();rmSync(directory,{recursive:true,force:true});}
 })();
});
