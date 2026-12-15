// Run against a disposable Phase 2 instance. This resets all in-memory fixtures.
const { chromium } = require('playwright-core');
const assert = require('node:assert/strict');
const base = 'http://localhost:5186';
const browserName = process.env.BROWSER_CHANNEL || 'chrome';

(async () => {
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
  const reset = () => context.request.post(base+'/api/mock/reset',{data:{}});
  const confirm = async () => {
    await find('#checked').check();
    await click('#execute');
    await click('dialog .danger');
  };
  try {
    assert.equal((await reset()).status(),200);
    await page.goto(base);
    await text('.profile','M9901001');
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

    const post = (name,data) => context.request.post(base+'/api/retirement/'+name,{data});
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
    await click('.primary');
    await find('#checked').check();
    await find('#retireDate').fill('2026-04-01');
    assert.ok(await find('#execute').isDisabled());
    assert.ok(!await find('#checked').isChecked());
    await click('.primary');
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
    await text('.profile','미사용');
    await text('.attendance','삭제할 근태기록이 없습니다');
    assert.ok(await find('footer').isHidden());
    await page.reload();
    await text('#notice','이미 퇴사');
    assert.ok(await find('footer').isHidden());
    console.log('PASS  모달 취소·실행, 서버 상태 변경, 재조회와 중복 차단');

    for (const id of ['9901003','9901004','9901005','9901006','9901007','9999999']) {
      await scenario(id);
      assert.ok(await find('footer').isHidden());
      assert.ok((await find('#notice').innerText()).length > 5);
    }
    console.log('PASS  미등록·누락·중복·퇴사·일부 처리 제한');
    await scenario('9901002');
    await text('.attendance','삭제할 근태기록이 없습니다');
    await confirm();
    await text('#notice','재조회로 검증');
    assert.deepEqual(await find('.counts b').allTextContents(),['1','0','1']);
    await scenario('9901008');
    await confirm();
    await text('#notice','전체 롤백');
    await click('.primary');
    await text('.profile','재직');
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
    assert.deepEqual(errors,[]);
  } finally {
    await reset();
    await browser.close();
  }
})().catch(error=>{console.error(error); process.exitCode=1;});
