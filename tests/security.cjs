const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const random = require('node:crypto').randomUUID;

require('./server.cjs')(async ({password,directory,base,start,stop}) => {
  const file = path.join(directory,'users.json');
  const read = () => JSON.parse(fs.readFileSync(file));
  const admin = read()[0];
  assert.equal(read().length,1);
  assert.ok(admin.Enabled && admin.Manager && admin.Hash !== password);
  const secret = random(), next = random(), db = random();
  const login = {loginId:'fixture',password};
  const member = {loginId:'second',password:secret};
  async function client() {
    const cookies = new Map();
    let token;
    async function call(url,data,status=200,extra={}) {
      const headers = {Cookie:[...cookies.values()].join('; '),...extra};
      if (data !== undefined) {
        headers['Content-Type']='application/json';
        headers['X-CSRF']=extra['X-CSRF'] ?? token ?? '';
      }
      const response = await fetch(base+'/api/'+url,{headers,method:data===undefined?'GET':'POST',
        body:JSON.stringify(data),redirect:'manual'});
      assert.equal(response.status,status,url+' status '+response.status+' expected '+status);
      for (const raw of response.headers.getSetCookie()) {
        assert.ok(!raw.includes(db) && !raw.includes(password));
        if (raw.startsWith('Lab.Login=')) assert.match(raw,/samesite=strict.*httponly/i);
        cookies.set(raw.split('=')[0],raw.split(';')[0]);
      }
      const body = await response.text();
      assert.ok(![secret,password,next,db].some(x=>body.includes(x)));
      return body ? JSON.parse(body) : null;
    }
    const refresh = async()=>token=(await call('auth/csrf')).token;
    await refresh();
    return {call,cookies,refresh,login:async data=>{await call('auth/login',data);await refresh();},
      settings:()=>call('settings'),snapshot:()=>[...cookies.values()].join('; '),token:()=>token};
  }
  const profile = path.join(directory,'connection.dat');
  fs.writeFileSync(profile,random());
  const A = await client();
  assert.equal((await fetch(base+'/api/settings',{method:'POST'})).status,401);
  const home = await fetch(base+'/',{redirect:'manual'});
  assert.equal(home.status,302);
  assert.equal(home.headers.get('location'),'/login.html');
  assert.equal(home.headers.get('cache-control'),'no-store');
  assert.ok(home.headers.get('content-security-policy').includes("default-src 'self'"));
  for (const api of ['settings','mock/scenarios','auth/me','users','users/audit','unregistered'])
    await A.call(api,undefined,401);
  for (const api of ['settings','settings/test','settings/schema','settings/disconnect','mock/reset',
    'retirement/preview','retirement/approve','retirement/execute','users','auth/password','auth/logout'])
    await A.call(api,{},401);
  await A.call('auth/login',login,403,{'X-CSRF':''});
  await A.call('auth/login',login,403,{Origin:'https://invalid.example'});
  await A.call('auth/login',{...login,password:secret},401);
  await A.call('auth/login',member,401);
  await A.login(login);
  const auth = A.snapshot();
  assert.equal((await A.settings()).saved,false);
  await A.call('settings/connect',{saved:true},404);
  await A.call('settings/forget',{confirmed:true},404);
  assert.ok(fs.existsSync(profile));
  await A.call('settings',undefined,401,{Cookie:'Lab.Login=invalid'});
  await A.call('mock/reset',{},403,{'X-CSRF':'invalid'});
  await A.call('mock/reset',{},403,{'X-CSRF':''});
  await A.call('mock/reset',{},403,{Origin:'https://invalid.example'});
  console.log('PASS 익명 API·기본 정책, 로그인 실패, 쿠키·위조 방지, Origin');
  const edit = {display:'Second',enabled:true,manager:false};
  const user = await A.call('users',{...member,display:'Second',manager:false});
  const endpoint = 'users/'+user.id;
  await A.call('users/'+admin.Id,edit,409);
  await A.call('users/'+admin.Id,{...edit,manager:true,enabled:false},409);
  const B = await client(), C = await client();
  await B.login(member);
  await C.login(login);
  await B.call('users',undefined,403);
  await B.call('users/audit',undefined,403);
  await B.call('users',{},403);
  await B.call('users/'+admin.Id,edit,403);
  await B.call('users/'+admin.Id+'/reset',{password:secret},403);
  console.log('PASS 등록·마지막 관리자·일반 사용자 권한');
  const target = {empNo:'9901001',retireDate:'2026-03-31'};
  const preview = () => A.call('retirement/preview',target);
  const review = await preview();
  const ticket = {target,confirmed:true,version:review.sql.version,token:review.token};
  await B.call('retirement/approve',ticket,409);
  await C.call('retirement/approve',ticket,409);
  await B.call('mock/reset',{});
  const approval = await A.call('retirement/approve',ticket);
  const execute = {target,confirmed:true,token:approval.token};
  await B.call('retirement/execute',execute,409);
  await C.call('retirement/execute',execute,409);
  await B.call('settings/disconnect',{});
  await A.call('retirement/execute',execute);
  assert.equal((await preview()).status,'completed');
  assert.ok((await B.call('retirement/preview',target)).token);
  await B.call('mock/reset',{});
  assert.equal((await preview()).status,'completed');
  await A.call('mock/reset',{});
  const pending = await preview();
  const approved = await A.call('retirement/approve',{...ticket,token:pending.token});
  const pending2 = await preview();
  await A.call('settings/disconnect',{});
  await A.call('retirement/execute',{target,confirmed:true,token:approved.token},409);
  await A.call('retirement/approve',{...ticket,token:pending2.token},409);
  console.log('PASS 조회·승인 세션 격리, Mock 독립성, 해제 후 토큰 무효');
  const config = {settings:{mode:'MSSQL',auth:'Sql',login:'dbFixture',server:'invalid.example'},password:db};
  const b0 = await B.settings(), c0 = await C.settings();
  for (const invalid of [{encryption:'Strict'}, {encryption:null}, {trustServerCertificate:'false'}])
    await A.call('settings',{...config,settings:{...config.settings,...invalid}},400);
  const applied = await A.call('settings',config);
  assert.equal(applied.settings.encryption,'Mandatory');
  assert.equal(applied.settings.trustServerCertificate,false);
  assert.deepEqual(await B.settings(),b0);
  assert.deepEqual(await C.settings(),c0);
  await B.call('settings/disconnect',{});
  await C.call('mock/reset',{});
  assert.deepEqual(await A.settings(),applied);
  for (const op of ['retirement/execute','retirement/approve','mock/reset']) await A.call(op,{},403);
  await A.call('retirement/preview',target,409);
  const off = await A.call('settings/disconnect',{});
  assert.notEqual(off.revision,applied.revision);
  assert.deepEqual(off.settings,b0.settings);
  assert.ok(!off.schema && !off.test && (await preview()).token);
  await A.call('settings/test',{},409);
  await A.call('settings',config,409,{'X-Lab-Revision':applied.revision});
  console.log('PASS 다른 사용자·동일 사용자 별도 DB 상태, 설정 버전, 해제 및 MSSQL 변경 차단');
  await B.call('settings',config);
  const oldB = B.snapshot();
  await A.call(endpoint,{...edit,enabled:false});
  await B.call('settings',undefined,401);
  await B.call('auth/login',member,403);
  await B.refresh();
  await B.call('auth/login',member,401);
  await A.call(endpoint,edit);
  await B.call('settings',undefined,401,{Cookie:oldB});
  await B.refresh();
  await B.login(member);
  assert.equal((await B.settings()).settings.mode,'Mock');
  await A.call(endpoint+'/reset',{password:next});
  await B.call('settings',undefined,401);
  await B.refresh();
  await B.login({...member,password:next});
  await B.call('auth/password',{current:next,password:secret});
  await B.call('settings',undefined,401);
  await B.refresh();
  await B.login(member);
  console.log('PASS 중지·재활성화, 초기화, 본인 변경 및 이전 세션 거부');
  const oldC = C.snapshot();
  await C.call('settings',config);
  const parallel = await Promise.all([C.call('auth/logout',{}),
    ...Array.from({length:5},()=>fetch(base+'/api/settings',{headers:{Cookie:oldC}}).then(r=>r.status))]);
  assert.ok(parallel.slice(1).every(code=>[200,401].includes(code)));
  await C.call('settings',undefined,401,{Cookie:oldC});
  await A.call('settings',config);
  const events = await A.call('users/audit');
  for (const name of ['login','logout','unauthenticated','forbidden','create','reset','disable','password','disconnect','db-test'])
    assert.ok(events.some(row=>row.event===name),name);
  const stored = fs.readFileSync(file,'utf8')+fs.readFileSync(path.join(directory,'security.jsonl'),'utf8');
  for (const sensitive of [password,secret,next,db,'invalid.example','dbFixture',A.token(),auth.split('Lab.Login=')[1],target.empNo,'Data Source='])
    assert.ok(!stored.includes(sensitive));
  console.log('PASS 동시 로그아웃·재사용 거부, 활동 이력 및 파일 민감값 제외');
  await start();
  await A.call('settings',undefined,401,{Cookie:auth});
  await A.refresh();
  await A.login(login);
  assert.equal((await A.settings()).settings.mode,'Mock');
  const D = await client();
  for (let i=0;i<11;i++) await D.call('auth/login',{...member,password:next},401);
  await D.call('auth/login',login,429);
  await stop();
  fs.writeFileSync(file,'{broken');
  await assert.rejects(start,/Server failed/);
  fs.unlinkSync(file);
  await assert.rejects(start,/Server failed/);
  console.log('PASS 재시작 후 초기화, 반복 로그인 제한, 사용자 파일 손상·누락 시 시작 거부');
}).catch(e=>{console.error(e);process.exitCode=1;});
