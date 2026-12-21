const {chromium}=require('playwright-core');
const {spawn}=require('node:child_process');
const {once}=require('node:events');
const net=require('node:net'),fs=require('node:fs'),path=require('node:path'),os=require('node:os');
const assert=require('node:assert/strict');
const id=require('node:crypto').randomUUID().replaceAll('-','');
const cwd=path.resolve(__dirname,'../phase4-test'),base='http://localhost:15422';
const channel=process.env.BROWSER_CHANNEL||'chrome';
let child,browser,page,log='',context;
async function stop(){
  if(browser)await browser.close();
  if(child && child.exitCode===null && !child.signalCode){const done=once(child,'exit');child.kill();await done}
}
async function launch(){
  log='';
  child=spawn(path.join(cwd,'Phase4Test.exe'),['--test-pipe',id],{cwd,windowsHide:true});
  for(const pipe of [child.stdout,child.stderr])pipe.on('data',s=>log+=s);
  for(let i=0;i<100&&!log.includes('Now listening on: '+base);i++){
    if(child.exitCode!==null)throw Error('startup');
    await new Promise(r=>setTimeout(r,100))
  }
  assert.ok(log.includes('Now listening on: '+base));
  // Kestrel reports listening before the single-use launch pipe is created.
  let socket;
  for(let i=0;i<50;i++){
    socket=net.connect('\\\\.\\pipe\\phase4-'+id);
    try{await once(socket,'connect');break}
    catch(e){if(e.code!=='ENOENT'||i===49)throw e;await new Promise(r=>setTimeout(r,50))}
  }
  const [chunk]=await once(socket,'data');socket.destroy();
  browser=await chromium.launch({channel});
  context=await browser.newContext({viewport:{width:1440,height:1000},permissions:['clipboard-read','clipboard-write']});
  page=await context.newPage();page.setDefaultTimeout(5500);
  page.on('pageerror',e=>console.log('pageerror',e.message));
  assert.equal((await context.request.get(base+'/api/history/'+require('node:crypto').randomUUID())).status(),401);
  await page.goto(chunk.toString());
  await page.waitForSelector('#results .profile');
}
const click=s=>page.locator(s).click();
const see=(s,t)=>page.locator(s).filter({hasText:t}).first().waitFor();
const snap=name=>page.screenshot({path:path.resolve(__dirname,'../artifacts/Phase4-3C-'+channel+'-'+name+'.png'),fullPage:true});
async function load(n){
  await page.fill('#empNo',''+(9901000+n));
  await page.fill('#retireDate','2026-03-31');
  await click('#search button[type=submit]');
  await see('.profile',''+(9901000+n));
}
async function start(){await page.check('#checked');await click('#execute');await click('dialog .danger')}
async function run(){
  await launch();
  const csrf=(await (await context.request.get(base+'/api/auth/csrf')).json()).token;
  const headers={'X-CSRF':csrf,Origin:base};
  const post=(route,data)=>context.request.post(base+'/api/'+route,{headers,data});
  assert.equal((await context.request.post(base+'/api/history',{data:{}})).status(),403);
  for(const endpoint of ['settings/connect','settings','retirement/execute','retirement/approve'])
    assert.ok([404,405].includes((await post(endpoint,{})).status()));
  const revision=(await (await context.request.get(base+'/api/test')).json()).revision;
  const query={target:{empNo:'9901003',retireDate:'2026-03-31'},revision};
  const pre=await (await post('test/inspect',query)).json();
  assert.equal(pre.view.planned.days,pre.view.data.days.length);
  assert.equal(pre.view.employeeName,'가상 사원');
  const invalid={...query,token:require('node:crypto').randomUUID()};
  const denied=[];
  for(let i=0;i<2;i++){
    const r=await (await post('test/execute',invalid)).json();
    assert.equal(r.error,'Stale');
    assert.equal(r.dmlAttempted,false);
    denied.push(r.id);
  }
  assert.notEqual(denied[0],denied[1]);
  const audit=fs.readFileSync(path.join(os.tmpdir(),'Phase4-'+id,'ITOperationsLab','security.jsonl'),'utf8')
    .trim().split(/\r?\n/).map(line=>JSON.parse(line)).filter(row=>row.Event==='IT.NoDml.Stale');
  assert.deepEqual(audit.map(row=>row.Target),denied);
  assert.ok(!JSON.stringify(audit).includes(invalid.token) && !JSON.stringify(audit).includes(query.target.empNo));
  assert.equal((await (await post('history',{})).json()).totals[0],0);
  console.log('PASS no-DML audit, distinct IDs, no token/employee, zero business totals');
  assert.equal(pre.executionSql.commands.length,3);
  assert.match(pre.executionSql.meter,/ROWCOUNT_BIG\(\).*XACT_STATE\(\).*@@TRANCOUNT/);
  assert.match(pre.executionSql.commands[0].parameters.join(' '),/@RetireDate = 20260331 \(Decimal\(8,0\)\)/);
  assert.ok(!/fingerprint|ignored-sensitive|Field086/i.test(JSON.stringify(pre)));
  assert.equal((await (await post('test/approve',{...query,token:pre.view.token,confirmed:true,warningConfirmed:false})).json()).state,'WarningRequired');
  console.log('PASS '+channel+' auth, isolation, DTO and warning');
  await load(6);
  await click('summary:has-text("SQL 미리보기")');
  await click('#copy');
  const original=await page.evaluate(()=>navigator.clipboard.readText());
  assert.ok(!original.includes('ROWCOUNT_BIG()'));
  assert.equal(await page.locator('#copy-execution').textContent(),'변경·검증 SQL 복사');
  assert.match(await page.locator('#results').textContent(),/트랜잭션 로직과 파라미터 선언/);
  await click('#copy-execution');
  const full=await page.evaluate(()=>navigator.clipboard.readText());
  assert.equal((full.match(/ROWCOUNT_BIG\(\)/g)||[]).length,3);
  assert.ok(full.includes('UPDATE')&&full.includes('DELETE'));
  await click('summary:has-text("변경 SQL 실행 구성 및 파라미터")');
  await see('#results details[open]','@EmpNo = 9901006');
  await click('summary:has-text("변경 SQL 실행 구성 및 파라미터")');
  console.log('PASS SQL preview, bindings and both copy actions');
  await see('.profile','인사발령일');await see('.attendance','처리 제외');
  await see('.summary-title','실행 차단');assert.equal(await page.locator('.after').count(),0);
  assert.match(await page.locator('.writes').textContent(),/미실행/);await snap('blocked');await click('#duplicates');await see('dialog','중복 2일');
  assert.equal(await page.locator('dialog tbody tr').count(),4);
  await click('#diagnose');assert.match(await page.evaluate(()=>navigator.clipboard.readText()),/IN \(20260401, 20260402\)/);
  await snap('duplicates');await page.keyboard.press('Escape');
  for(const [n,reason] of [[4,'일치하지'],[5,'계정이 존재하지'],[7,'직접 확인'],[8,'완료'],[9,'여러 건'],[10,'여러 건'],[11,'인사정보가 없습니다']]){
    await load(n);await see('#notice',reason);assert.ok(await page.isDisabled('#execute'))
  }
  await load(7);
  assert.deepEqual(await page.locator('#notice li').evaluateAll(items=>items.map(item=>item.dataset.reason)),['MissingAccount','DuplicateDay']);
  await load(3);await see('.attendance','삭제 예정');await start();await see('dialog','이미 퇴사');await snap('warning');await click('dialog .outline');
  assert.equal((await (await post('history',{})).json()).totals[0],0);
  await load(3);await start();await click('dialog .danger');await see('.ledger h1','퇴사 처리 완료');await snap('result');
  await load(3);await see('#notice','완료');await see('.summary-title','처리 완료');
  console.log('PASS policy, diagnostics, warning cancel and commit');
  for(const [n,status] of [[1,'퇴사 처리 완료'],[2,'퇴사 처리 완료'],[12,'롤백 확인'],[13,'롤백 확인'],[14,'롤백 확인'],[15,'롤백 확인'],[16,'롤백 확인'],[17,'COMMIT 결과'],[18,'ROLLBACK 결과'],[19,'최종 재조회 실패']]){
    await load(n);await start();await see('.ledger h1',status);
    if(n===14)await see('.facts','최종 삭제0건');
    if(n===17)await see('.facts','최종 삭제미확인')
  }
  await click('[data-page=history]');await see('#jobs','롤백 확인');await snap('history');
  await page.fill('[name=employee]','9901017');await click('.filters button');await page.waitForFunction(()=>document.querySelectorAll('#jobs tbody tr').length===1);
  await click('#jobs a');await see('#verify','수동 확인');
  await page.fill('[name=reason]','테스트 확인');await page.fill('[name=evidence]','<b>확인</b>');await click('#verify button');
  await see('.ledger','<b>확인</b>');
  console.log('PASS outcomes, history, filter, manual evidence');
  await stop();await launch();
  await load(18);await start();await see('#notice','미확정');
  await click('[data-page=history]');await see('#jobs','실행 차단');
  console.log('PASS restart and durable guard');
  const other=await context.newPage();
  await other.goto(base+'/#history');
  await other.waitForSelector('#jobs');
  const fresh=(await (await context.request.get(base+'/api/test')).json()).revision;
  const send=(tab,route,body)=>tab.evaluate(async ({route,body})=>{
    const {api}=await import('/ui.js');
    return api('test/'+route,body);
  },{route,body});
  const data={target:{empNo:'9901001',retireDate:'2026-03-31'},revision:fresh};
  const ticket=await send(page,'inspect',data);
  const permit=await send(page,'approve',{...data,token:ticket.view.token,confirmed:true,warningConfirmed:false});
  const both=await Promise.all([page,other].map(tab=>send(tab,'execute',{...data,token:permit.token})));
  assert.deepEqual(both.map(r=>r.state).sort(),['Blocked','Committed']);
  const latest=await send(page,'inspect',{...data,target:{...data.target,empNo:'9901002'}});
  await send(other,'reset',{});
  headers['X-CSRF']=(await (await context.request.get(base+'/api/auth/csrf')).json()).token;
  const stale=await post('test/approve',{target:latest.view.target,revision:fresh,token:latest.view.token,confirmed:true,warningConfirmed:false});
  assert.equal((await stale.json()).state,'Refresh');
  console.log('PASS concurrent tabs, reset and revision');
}
run().catch(async e=>{
  console.error(e.message.split('Call log')[0].replace(/#[A-F0-9]{64}/g,'#'));
  if(page&&!page.isClosed())console.log((await page.locator('body').innerText({timeout:800}).catch(()=>'' )).slice(-520));
  console.log(log.split('\n').filter(x=>/Exception|fail:/.test(x)).slice(-6));
  process.exitCode=1;
}).finally(async()=>{await stop();const root=path.join(os.tmpdir(),'Phase4-'+id);
  if(path.dirname(root)===os.tmpdir() && /^[a-f0-9]{32}$/.test(id))fs.rmSync(root,{recursive:true,force:true})
});
