// The test executable supplies FakeSql and receives the launch URL in memory only.
const {chromium} = require('playwright-core');
const assert = require('node:assert/strict');
const {spawn,spawnSync} = require('node:child_process');
const path = require('node:path');
const fs = require('node:fs');
const net = require('node:net');
const {once} = require('node:events');
const {randomUUID} = require('node:crypto');
const base = 'http://localhost:5186';
const cwd = path.resolve(__dirname,process.env.LAB_REGRESSION_BUILD==='1'?'../artifacts/Phase42Regression':'../release');
const helper = path.resolve(__dirname,'bin/Debug/net10.0/OperationsLab.Tests.exe');
const root = fs.mkdtempSync(path.join(require('node:os').tmpdir(),'lab-personal-'));
const folder = path.join(root,'ITOperationsLab');
const file = path.join(folder,'connection.dat');
const env = {...process.env,LOCALAPPDATA:root};
const secret = randomUUID();
let child, output = '', key, stage = 'startup';
async function stop() {
  if (child && child.exitCode === null && !child.signalCode) {
    const done = once(child,'exit');
    child.kill();
    await done;
  }
}
async function start() {
  await stop();
  const pipe = 'lab-'+randomUUID();
  output = '';
  child = spawn(helper,['local-browser',pipe],{cwd,env,windowsHide:true});
  child.stdout.on('data',s=>output+=s);
  child.stderr.on('data',s=>output+=s);
  for (let i=0; i<120; i++) {
    if (child.exitCode !== null) throw Error('host stopped');
    if (output.includes('Now listening on: '+base)) break;
    await new Promise(r=>setTimeout(r,100));
  }
  assert.ok(output.includes('Now listening on: '+base));
  const socket = net.connect('\\\\.\\pipe\\'+pipe);
  socket.setTimeout(8000,()=>socket.destroy(Error('launch timeout')));
  const [chunk] = await once(socket,'data');
  socket.destroy();
  const url = chunk.toString();
  assert.ok(url.startsWith(base+'/local.html#') && !url.includes('?'));
  key = url.split('#')[1];
  assert.ok(key.length===64);
  return url;
}
async function main() {
  const browser = await chromium.launch({channel:process.env.BROWSER_CHANNEL || 'chrome'});
  try {
    let url = await start();
    stage = 'port';
    const collision = spawnSync(path.join(cwd,'OperationsLab.exe'),[],{cwd,windowsHide:true,
      env:{...env,LOCALAPPDATA:path.join(root,'second')},timeout:6000});
    assert.equal(collision.status,1);
    assert.ok(collision.stderr.toString().includes('5186'));
    assert.ok(!fs.existsSync(path.join(folder,'users.json')));
    const ctx = await browser.newContext();
    const request = ctx.request;
    const get = route=>request.get(base+'/api/'+route);
    const post = (route,data,headers)=>request.post(base+'/api/'+route,{data,headers});
    stage = 'anonymous';
    assert.equal((await get('settings')).status(),401);
    assert.equal((await get('auth/local')).status(),401);
    const anon = await (await get('auth/csrf')).json();
    assert.ok(!JSON.stringify(anon).includes(key));
    const headers = {'X-CSRF':anon.token,Origin:base};
    assert.equal((await post('auth/local',{key},{Origin:base})).status(),403);
    assert.equal((await post('auth/local',{key},{...headers,Origin:'https://invalid.example'})).status(),403);
    assert.equal((await post('auth/local',{key:'0'.repeat(64)},headers)).status(),401);
    console.log('PASS Local port collision, no users, anonymous, origin and CSRF checks');
    const page = await ctx.newPage();
    page.setDefaultTimeout(6000);
    const find = s=>page.locator(s);
    const click = s=>find(s).click();
    const text = (s,t)=>find(s).filter({hasText:t}).first().waitFor();
    const status = async()=> (await get('settings')).json();
    const authenticate = async address=>{
      await page.goto(address);
      await text('#who','Local');
      await text('.profile','M9901001');
      assert.ok(page.url()===base+'/');
      assert.ok(await find('[data-page=users]').isHidden());
      headers['X-CSRF'] = (await (await get('auth/csrf')).json()).token;
      assert.equal((await post('auth/local',{key},headers)).status(),401);
      assert.equal((await get('users')).status(),403);
      assert.equal((await post('auth/password',{},headers)).status(),403);
      assert.equal((await get('users/audit')).status(),403);
    };
    stage = 'browser login';
    await authenticate(url);
    assert.equal((await status()).settings.mode,'Mock');
    await click('[data-page=settings]');
    await text('#savedState','없음');
    assert.ok(!await find('#remember').isChecked());
    await find('[name=server]').fill('fixture.invalid');
    await find('[name=auth]').selectOption('Sql');
    await find('[name=login]').fill('test-login');
    const encryption = find('[name=encryption]');
    const trust = find('[name=trustServerCertificate]');
    assert.equal(await encryption.inputValue(),'Mandatory');
    assert.ok(!await trust.isChecked() && await find('#trustWarning').isHidden());
    await encryption.selectOption('Optional');
    await text('#optionalWarning','암호화되지 않을 수');
    await trust.check();
    await text('#trustWarning','검증을 생략');
    await trust.uncheck();
    assert.ok(await find('#trustWarning').isHidden());
    await find('#dbPassword').fill(secret);
    await find('#remember').check();
    stage = 'connect';
    await click('#apply');
    await text('#columns','필수 컬럼 9개');
    await text('#identity','LocalDatabase');
    await text('#savedState','있음');
    assert.ok(fs.existsSync(file));
    const data = await status();
    assert.ok(data.saved && data.schema.length===9 && !JSON.stringify(data).includes(secret));
    assert.equal(data.settings.encryption,'Optional');
    assert.equal(data.settings.trustServerCertificate,false);
    assert.equal(await find('#dbPassword').inputValue(),'');
    stage = 'FakeSql profile';
    await click('[data-page=retirement]');
    await find('#empNo').fill('0001009');
    await find('#retireDate').fill('2026-03-31');
    const response = page.waitForResponse(r=>r.url()===base+'/api/retirement/preview');
    await click('#search .primary');
    const review = await (await response).json();
    assert.equal(review.employeeName,'가상<em>직원</em>');
    assert.equal(review.status,'completed');
    assert.equal(review.token,null);
    assert.equal(review.data.people[0].Field029,'      ');
    assert.equal(review.data.accounts[0].Field093,'      ');
    assert.ok(!JSON.stringify(review).includes('do-not-return'));
    await text('.profile','가상<em>직원</em>');
    assert.equal(await find('.profile em').count(),0);
    assert.equal(await find('.profile dl div').filter({hasText:'매장코드'}).locator('dd').textContent(),'');
    await text('.profile','[71]퇴사');
    await text('.profile','인사발령일');
    await text('.summary-title','처리 완료');
    await text('#notice','이미 퇴사');
    await click('[data-page=settings]');
    console.log('PASS FakeSql Field006 escaping, blank CHAR codes and completed status');
    stage = 'connect';
    assert.ok(!JSON.stringify(await ctx.cookies()).includes(secret));
    assert.ok(await page.evaluate(()=>!localStorage.length && !sessionStorage.length));
    const acl = spawnSync('powershell.exe',['-NoProfile','-Command',`
      $ErrorActionPreference='Stop'
      $file=Join-Path $env:LOCALAPPDATA 'ITOperationsLab/connection.dat'
      $rules=[IO.File]::GetAccessControl($file).GetAccessRules($true,$true,[System.Security.Principal.SecurityIdentifier])
      $allowed=@('S-1-5-18','S-1-5-32-544',[System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
      if ($rules.Count -ne 3 -or ($rules | Where-Object { $_.IdentityReference.Value -notin $allowed -or !$_.IsInherited })) { exit 1 }
    `],{env,windowsHide:true});
    assert.equal(acl.status,0);
    const encrypted = fs.readFileSync(file);
    const history = fs.readFileSync(path.join(folder,'security.jsonl'),'utf8');
    for (const item of [secret,key,'test-login','fixture.invalid','Data Source=',review.employeeName]) {
      assert.ok(!encrypted.includes(item) && !history.includes(item) && !output.includes(item));
    }
    for (const route of ['retirement/approve','retirement/execute','mock/reset'])
      assert.equal((await post(route,{},headers)).status(),403);
    const mixed = {saved:true,input:{settings:{mode:'MSSQL',server:'other.invalid'}}};
    assert.equal((await post('settings/connect',mixed,headers)).status(),400);
    await click('#releaseDb');
    await text('#configStatus','해제하고');
    assert.ok((await status()).saved && (await status()).settings.mode==='Mock');
    await page.reload();
    await text('#savedState','있음');
    assert.equal((await status()).settings.server,'');
    console.log('PASS Local launch, session, protected API, DPAPI, no cleartext, disconnect and refresh');
    stage = 'restart';
    url = await start();
    assert.equal((await get('settings')).status(),401);
    await authenticate(url);
    await click('[data-page=settings]');
    await text('#savedState','있음');
    assert.equal((await status()).settings.mode,'Mock');
    assert.equal(await find('#source').inputValue(),'saved');
    await click('#apply');
    await text('#columns','필수 컬럼 9개');
    assert.equal((await status()).settings.login,'test-login');
    await text('#identity','Optional');
    assert.equal((await status()).settings.trustServerCertificate,false);
    assert.equal((await post('settings/forget',{confirmed:false},headers)).status(),400);
    await click('#forget');
    await click('dialog .outline');
    assert.ok(fs.existsSync(file));
    await click('#forget');
    await click('dialog .danger');
    await text('#savedState','없음');
    assert.ok(!fs.existsSync(file));
    const off = await status();
    assert.ok(!off.saved && !off.test && !off.schema && off.settings.mode==='Mock');
    await click('#account summary');
    await click('#logout');
    await text('[role=status]','다시 실행');
    assert.equal((await get('settings')).status(),401);
    console.log('PASS Local restart, stored profile, deletion confirmation and logout recovery');
  } finally { await browser.close(); }
}
main().catch(e=>{
  // No launch URLs, browser request bodies or credentials in diagnostics.
  console.error('FAIL',stage,e.name,e.stack?.split('\n').find(l=>l.includes('local.cjs:')));
  process.exitCode=1;
}).finally(async()=>{await stop();fs.rmSync(root,{force:true,recursive:true});});
