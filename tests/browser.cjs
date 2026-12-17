// Run against a disposable Phase 3 instance. This resets all in-memory fixtures.
const { chromium } = require('playwright-core');
const assert = require('node:assert/strict');
const base = 'http://localhost:5186';
const browserName = process.env.BROWSER_CHANNEL || 'chrome';

require('./server.cjs')(async ({password}) => {
  const browser = await chromium.launch({channel:browserName});
  const context = await browser.newContext({viewport:{width:1440,height:900}, locale:'ko-KR'});
  const page = await context.newPage();
  page.setDefaultTimeout(4500);
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  const find = selector => page.locator(selector);
  const click = selector => find(selector).click();
  const text = async (selector, part) => find(selector).filter({hasText:part}).first().waitFor();
  const scenario = async id => {
    await click('#scenarios');
    await click('[data-no="' + id + '"]');
    await page.waitForFunction(id => document.querySelector('#empNo').value === id &&
      !document.querySelector('#scenarios').disabled, id);
  };
  try {
    await page.goto(base);
    await find('#loginId').fill('fixture');
    await find('#password').fill(password);
    await click('form button');
    await text('.profile','M9901001');
    const headers = {'X-CSRF':(await (await context.request.get(base+'/api/auth/csrf')).json()).token};
    const reset = () => context.request.post(base+'/api/mock/reset',{headers,data:{}});
    const confirm = async () => {
      await find('#checked').check();
      await click('#execute');
      await click('dialog .danger');
    };
    assert.equal((await (await context.request.get(base+'/api/settings')).json()).settings.mode,'Mock');
    assert.equal((await reset()).status(),200);
    await page.goto(base);
    await text('.profile','M9901001');
    const profileField = label => find('.profile dl div').filter({has:page.getByText(label,{exact:true})}).locator('dd');
    assert.equal(await profileField('사원명').innerText(),'김하늘');
    assert.equal(await profileField('매장코드').innerText(),'D102');
    assert.equal(await profileField('인사발령코드').innerText(),'01');
    assert.equal(await find('.profile dt').filter({hasText:'매장명'}).count(),0);
    assert.equal(await find('.attendance tbody tr').count(),5);
    assert.ok(await find('#execute').isDisabled());
    await click('.sql > summary');
    await text('.params','20260331');
    await text('.sql-meta','LocalDatabase');
    await text('.sql-meta','Mock');
    await text('.writes','예상 5건');
    const fs = require('node:fs');
    const path = require('node:path');
    const source = file => fs.readFileSync(path.join(__dirname,'../src/Retirement/Sql',file),'utf8');
    const files = ['UpdateEmployee.sql','DeleteAttendance.sql','UpdateAccount.sql'];
    const reads = ['SelectEmployee.sql','SelectAttendance.sql','SelectAccount.sql'];
    await click('.reads summary');
    assert.deepEqual(await find('.reads pre').allTextContents(), reads.map(source));
    assert.deepEqual(await find('.writes pre').allTextContents(), files.map(source));
    assert.equal(await find('.sql [contenteditable]').count(),0);
    const sql = files.map(source).join('\n');
    assert.match(sql,/Field052 = @EmpNo\s+AND Field050 > @RetireDate/);
    assert.match(sql,/WHERE Field002 = @EmpNo;/);
    assert.match(sql,/WHERE Field085 = @UserId;/);
    // Keep the user's system clipboard untouched.
    await page.evaluate(() => Object.defineProperty(navigator,'clipboard',{value:{writeText:async s=>window.copied=s}}));
    await click('#copy');
    assert.equal(await page.evaluate(()=>window.copied),sql);
    console.log('PASS  조회 및 SQL 파라미터·복사 내용');

    const post = (name,data) => context.request.post(base+'/api/retirement/'+name,{headers,data});
    const target = {empNo:'9901001',retireDate:'2026-03-31'};
    const preview = async () => (await post('preview',target)).json();
    const initial = await preview();
    assert.equal(await find('.sql-meta code').innerText(),initial.sql.version);
    const bare = {target,token:initial.token,confirmed:true};
    assert.equal((await post('execute',bare)).status(),409);
    assert.equal((await post('execute',{target,confirmed:true})).status(),409);
    assert.equal((await post('approve',{...bare,token:(await preview()).token,confirmed:false,version:initial.sql.version})).status(),400);
    const approve = {...bare,token:(await preview()).token,version:initial.sql.version};
    assert.equal((await post('approve',{...approve,version:'unapproved'})).status(),409);
    const permit = await (await post('approve',{...approve,token:(await preview()).token})).json();
    assert.ok(permit.token);
    for (const extra of [{sql:'arbitrary text'}, {file:'Original.sql'}, {userId:'other'}, {planned:{days:0}}]) {
      assert.equal((await post('preview',{...target,...extra})).status(),400);
      assert.equal((await post('execute',{...bare,token:permit.token,...extra})).status(),400);
    }
    assert.equal((await post('execute',{...bare,token:permit.token,target:{...target,empNo:'9901002'}})).status(),409);
    assert.deepEqual((await preview()).data,initial.data);
    assert.equal((await context.request.get(base+'/Retirement/Sql/UpdateEmployee.sql')).status(),404);
    console.log('PASS  승인 없는 API 실행 및 임의 SQL·파일·대상 변경 차단');

    await find('#checked').check();
    await find('#empNo').fill('9901002');
    assert.ok(await find('footer').isHidden());
    await find('#empNo').fill('9901001');
    assert.equal(await find('.profile').count(),0);
    await click('#search .primary');
    await find('#checked').check();
    await find('#retireDate').fill('2026-04-01');
    assert.ok(await find('#execute').isDisabled());
    assert.ok(!await find('#checked').isChecked());
    await click('#search .primary');
    await text('.total','4건');
    await click('#clear');
    assert.equal(await find('#empNo').inputValue(),'');
    assert.equal(await find('#retireDate').inputValue(),'');
    console.log('PASS  입력 변경 및 초기화 시 실행 제한');

    await scenario('9901001');
    await find('#checked').check();
    await click('#execute');
    for (const part of ['9901001','2026-03-31','5건']) await text('dialog',part);
    await click('dialog .outline');
    await text('.available','처리 가능');
    await click('#execute');
    await click('dialog .danger');
    await text('#notice','재조회로 검증');
    assert.deepEqual(await find('.counts b').allTextContents(),['1','5','1']);
    await text('.profile dd','N');
    await text('.attendance','삭제할 근태기록이 없습니다');
    assert.ok(await find('footer').isHidden());
    await page.reload();
    await text('#notice','이미 퇴사');
    assert.ok(await find('footer').isHidden());
    console.log('PASS  모달 취소·실행, 서버 상태 변경, 재조회와 중복 차단');

    for (const id of ['9901003','9901004','9901005','9901006','9999999']) {
      await scenario(id);
      assert.ok(await find('footer').isHidden());
      assert.ok((await find('#notice').innerText()).length > 5);
      assert.equal(await find('.details .after').count(),0);
      assert.doesNotMatch(await find('.attendance').innerText(),/삭제 예정/);
    }
    await scenario('9901007');
    await text('#notice','일부 항목');
    await text('.attendance','삭제 예정');
    await confirm();
    await text('#notice','재조회로 검증');
    console.log('PASS  미등록·누락·중복·퇴사 경고 및 부분 처리 검토');
    await scenario('9901002');
    await text('.attendance','삭제할 근태기록이 없습니다');
    await confirm();
    await text('#notice','재조회로 검증');
    assert.deepEqual(await find('.counts b').allTextContents(),['1','0','1']);
    await scenario('9901008');
    await confirm();
    await text('#notice','전체 롤백');
    await click('#search .primary');
    await text('.profile dd','01');
    await text('.total','5건');
    console.log('PASS  0건 성공 및 실패 후 롤백 재조회');

    await scenario('0001009');
    await text('.total','80건');
    assert.ok(await find('.scroll').evaluate(el=>el.scrollHeight>el.clientHeight));
    for (const width of [1440,1280,1100,1024,850,760,390,360]) {
      await page.setViewportSize({width,height:900});
      assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),'overflow '+width);
    }
    await page.setViewportSize({width:1366,height:768});
    await click('#reset');
    await click('dialog .danger');
    await text('.profile','M9901001');
    await text('.available','처리 가능');
    await click('[data-page=dashboard]');
    await click('.shortcut');
    await text('.available','처리 가능');
    console.log('PASS  대량 목록·화면 너비·초기화·메뉴 이동');
    const ticket = await preview();
    const approved = await (await post('approve',{...approve,token:ticket.token})).json();
    await click('[data-page=settings]');
    await text('#targetDatabase','LocalDatabase');
    assert.equal(await find('input[name=database]').count(),0);
    const injected = await context.request.post(base+'/api/settings',{headers,data:{settings:{mode:'Mock',database:'other'}}});
    assert.equal(injected.status(),400);
    await find('select[name=mode]').selectOption('MSSQL');
    await find('input[name=server]').fill('invalid.example');
    await find('select[name=auth]').selectOption('Sql');
    await find('input[name=login]').fill('test-user');
    await find('[name=trustServerCertificate]').check();
    await text('#trustWarning','검증을 생략');
    const sentinel = require('node:crypto').randomUUID();
    await find('#dbPassword').fill(sentinel);
    await click('#apply');
    await text('.mock','MSSQL');
    assert.equal(await find('#dbPassword').inputValue(),'');
    const status = await (await context.request.get(base+'/api/settings')).text();
    assert.ok(!status.includes(sentinel) && !status.includes('password'));
    assert.equal(JSON.parse(status).settings.trustServerCertificate,true);
    assert.equal(JSON.parse(status).settings.encryption,'Mandatory');
    assert.ok(await find('[name=trustServerCertificate]').isChecked());
    assert.ok(await page.evaluate(()=>!localStorage.length && !sessionStorage.length));
    await click('[data-page=retirement]');
    await text('#readOnly','변경 기능은 제공되지 않습니다');
    assert.ok(await find('#execute').isDisabled() && await find('#execute').isVisible());
    assert.equal(await find('.profile').count(),0);
    assert.equal((await post('preview',target)).status(),409);
    assert.equal((await post('execute',{...bare,token:approved.token})).status(),403);
    assert.equal((await post('approve',approve)).status(),403);
    assert.equal((await post('execute',{...bare,mode:'Mock'})).status(),403);
    assert.equal((await reset()).status(),403);
    console.log('PASS  MSSQL 설정 및 응답, 변경 API 차단 (DB 연결 시도 없음)');
    // Only the browser receives this fixture. It never opens a database connection.
    const sample = structuredClone(initial);
    sample.token = null;
    sample.sql.environment = 'MSSQL';
    sample.status = 'partial';
    sample.message = '일부 항목이 이미 목표 값입니다.';
    sample.trace = {
      server:'fixture',database:'LocalDatabase',warning:'Field050에 시간이 포함됩니다.',
      runs:reads.map((file,i)=>({file,parameters:[i === 2 ? '@UserId = M9901001 (NVarChar(33))' : '@EmpNo = 9901001 (NVarChar(32))'],rows:i===1?5:1,ms:i+1,success:true}))
    };
    sample.data.info = null;
    sample.data.people[0].Field025 = '71';
    sample.data.days[0].Field050 = '2026-04-05 12:00:00';
    await page.route('**/api/retirement/preview',route=>route.fulfill({json:sample}));
    await find('#empNo').fill(target.empNo);
    await find('#retireDate').fill(target.retireDate);
    await click('#search .primary');
    await text('.profile','미확인');
    assert.equal(await profileField('사원명').innerText(),'미확인');
    assert.equal(await profileField('인사발령코드').innerText(),'[71]퇴사');
    await text('.attendance','시간이 포함');
    await text('.attendance','12:00:00');
    await click('.sql > summary');
    await text('.reads','성공 · 5건');
    await text('.reads','NVarChar(32)');
    await text('.reads','NVarChar(33)');
    await text('.sql-meta','기본 연결 DB LocalDatabase');
    await text('.sql-meta','SQL 업무 대상 DB LocalDatabase');
    await text('.writes','미실행');
    await text('.sql-meta','fixture');
    assert.ok(await find('#execute').isDisabled());
    const hr = sample.data.people[0];
    hr.Field026 = '20260115';
    for (const [primary,secondary,expected,code,label] of [
      ['001234','009876','001234','60','[60]재직'],
      ['      ','000042','000042','ZX','ZX'],
      ['','      ','','71','[71]퇴사']
    ]) {
      hr.Field029 = primary;
      hr.Field025 = code;
      sample.data.accounts[0].Field093 = secondary;
      sample.employeeName = '가상 직원 '+code;
      await click('#search .primary');
      await text('.profile',sample.employeeName);
      assert.equal(await profileField('매장코드').textContent(),expected);
      assert.equal(await profileField('인사발령코드').innerText(),label);
      assert.equal(await profileField('인사발령일').innerText(),'20260115');
      assert.match(await find('#search label:has(#retireDate)').innerText(),/퇴사일/);
      const row = column=>find('.details tr').filter({hasText:column}).locator('td');
      assert.deepEqual(await row('Field026').allTextContents(),['인사발령일','Field026','20260115','','20260331']);
      assert.deepEqual(await row('Field025').allTextContents(),['인사발령코드','Field025',code,'','71']);
    }
    console.log('PASS 사원명·매장코드 우선순위·코드명 및 변경 전후 원본');
    await page.unroute('**/api/retirement/preview');
    console.log('PASS  조회 전용 화면의 실행 정보·변경 미실행 표시 (응답 대역)');
    await click('[data-page=settings]');
    await find('select[name=mode]').selectOption('Mock');
    await click('#apply');
    await text('.mock','Mock 모드');
    assert.equal((await post('execute',{...bare,token:approved.token})).status(),409);
    assert.deepEqual((await preview()).data,initial.data);
    console.log('PASS  환경 전환 후 이전 승인 무효화');
    const peer = await context.newPage();
    await peer.goto(base);
    await peer.locator('.profile').waitFor();
    await click('#releaseDb');
    await text('#configStatus','해제하고');
    await peer.locator('.profile').waitFor({state:'detached'});
    await peer.close();
    await click('[data-page=users]');
    await text('.activity','로그인');
    await click('#addUser');
    await find('dialog input[name=loginId]').fill('browserUser');
    await find('dialog input[name=display]').fill('테스트 사용자');
    await find('dialog input[name=password]').fill(require('node:crypto').randomUUID());
    await click('dialog form button');
    await text('.roster','테스트 사용자');
    await click('[data-edit="1"]');
    await find('dialog input[name=display]').fill('테스트 이름 변경');
    await find('dialog input[name=enabled]').uncheck();
    await click('dialog form button');
    await text('.roster','중지');
    await text('.roster','테스트 이름 변경');
    await click('#account summary');
    await click('#disconnect');
    await page.waitForFunction(()=>!document.querySelector('#account').open);
    await click('#account summary');
    await click('#logout');
    await find('#loginId').waitFor();
    assert.equal((await context.request.get(base+'/api/settings')).status(),401);
    console.log('PASS 탭 동기화·사용자 등록·수정·활동 이력·해제·로그아웃');
    assert.deepEqual(errors,[]);
  } finally {
    await browser.close();
  }
}).catch(error=>{console.error(error); process.exitCode=1;});
