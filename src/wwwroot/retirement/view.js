import { icon, esc, format } from '../ui.js';

const badge = (text, color) => `<span class="badge ${color}">${text}</span>`;

function profile({ target, data, status, sql, employeeName }) {
  const hr = data.people.length === 1 ? data.people[0] : null;
  const account = data.accounts.length === 1 ? data.accounts[0] : null;
  const name = employeeName ?? data.info?.name;
  const storeCode = [hr?.Field029, account?.Field093].find(value => value?.trim()) ?? '';
  const code = hr?.Field025;
  const codeLabel = code === '60' ? '[60]재직' : code === '71' ? '[71]퇴사' : code ?? 'NULL';
  const fields = [
    ['사원번호', esc(hr?.Field002 ?? target.empNo)], ['사원명', esc(name?.trim() ? name : '미확인')],
    ['매장코드', esc(storeCode)],
    ['인사발령코드', hr ? badge(esc(codeLabel), 'gray') : '확인 필요'],
    ['인사발령일', hr ? esc(hr.Field026 === '' ? '빈 문자열' : hr.Field026 ?? 'NULL') : '—'],
    ['IT 계정 ID', esc(account?.Field085 ?? sql.bindings.userId)],
    ['계정 사용 여부', account ? badge(esc(account.Field092 ?? 'NULL'), 'gray') : '확인 필요']
  ];
  return `<section class="card profile">
    <h2>${icon('id')}대상자 기본정보
    ${status === 'ready' ? '<span class="available">' + icon('check') + (sql.environment === 'MSSQL' ? '조회 완료' : '처리 가능') + '</span>' : ''}</h2>
    <dl>${fields.map(([key,value]) => `<div><dt>${key}</dt><dd>${value}</dd></div>`).join('')}</dl>
  </section>`;
}

function counts(numbers, done, planned, status) {
  const cards = [
    ['userEdit','blue',planned||done?'인사정보 변경':'인사정보', numbers.hr],
    ['trash','red',planned||done?'근태기록 삭제':'입력일 이후 근태', numbers.days],
    ['lock','purple',planned||done?'IT 계정 비활성화':'IT 계정', numbers.account]
  ];
  return `<section><h2 class="summary-title">${done ? '처리 결과' : planned ? '처리 예정 요약' : status==='completed'?'처리 완료 · 조회 결과':'실행 차단 · 조회 결과'}</h2>
    <div class="counts">${cards.map(([key,color,title,n]) =>
      `<div class="card ${color}"><span>${icon(key)}</span>${title}<b>${n}</b>건</div>`).join('')}</div></section>`;
}

function table(title, rows, ready) {
  return `<section class="card panel"><h2>${title} ${ready ? '변경 내역' : '현재 값'}</h2>
    <table><thead><tr><th>항목</th><th>컬럼명</th>${ready ? '<th>변경 전</th><th aria-label="변경 방향"></th><th>변경 후</th>' : '<th>현재 값</th>'}</tr></thead>
    <tbody>${rows.map(([label,column,before,after]) => `<tr><td>${label}</td><td class="column">${column}</td>
      <td>${before === '' ? '<span class="muted">빈 문자열</span>' : esc(before ?? 'NULL')}</td>
      ${ready ? `<td>${icon('arrow')}</td><td class="after">${after}</td>` : ''}</tr>`).join('')}</tbody></table>
  </section>`;
}

function details({ data, sql, trace }, ready) {
  const empty = '<span class="empty">빈 문자열</span>';
  const personnel = data.people.map((hr,i) => table('인사정보' + (data.people.length>1?' '+(i+1):''), [
    ['인사발령코드','Field025',hr.Field025,'71'],
    ['인사발령일','Field026',hr.Field026,esc(sql.bindings.retireDate)],
    ['부서코드','Field029',hr.Field029,empty]
  ], ready)).join('') || '<p class="card absent">인사정보 조회 결과 없음</p>';
  const account = data.accounts.map((acct,i) => table('IT 계정' + (data.accounts.length>1?' '+(i+1):''), [
    ['소속 부서','Field093',acct.Field093,empty],
    ['사용 여부','Field092',acct.Field092,'N']
  ], ready)).join('') || '<p class="card absent">IT 계정 조회 결과 없음</p>';
  const rows = data.days.map(d => `<tr><td>${esc(d.Field052)}</td><td>${esc(format(d.Field050))}</td>
    <td>${ready ? badge('삭제 예정','red') : '처리 제외'}</td></tr>`).join('');
  return `<div class="details"><div>${personnel}${account}</div>
    <section class="card attendance">
      <h2>${ready ? '근태기록 삭제 내역' : '입력일 이후 근태기록'}<span class="total">총 <b>${data.days.length}</b>건</span></h2>
      <div class="scroll">
        <table><thead><tr><th>사원번호</th><th>근태일자</th><th>처리 상태</th></tr></thead>
        <tbody>${rows || '<tr><td colspan="3">삭제할 근태기록이 없습니다.</td></tr>'}</tbody></table>
      </div>
      <p>${icon('info')}${esc(trace?.warning ?? (trace ? '원본 SQL의 Field050 > @RetireDate 조건에 해당하는 행입니다.' : '퇴사일 당일 및 이전 근태기록은 유지됩니다.'))}</p>
    </section></div>`;
}

function sqlPanel({ sql, planned, status, trace }, eligible) {
  const values = sql.bindings;
  const counts = [planned.hr, planned.days, planned.account];
  const steps = (items, write) => items.map((step, i) => `
    <section class="statement">
      <h3>${i+1}. ${esc(step.file)} <span>${esc(step.table)}</span>
        ${write ? `<strong class="${i === 1 ? 'risk' : ''}">${status === 'failed' ? '건수 미확인' : !eligible ? '처리 제외' : '예상 ' + counts[i] + '건'}${trace || !eligible ? ' · 미실행' : ''}</strong>` : ''}
      </h3>
      <div class="binding">${(write || !trace ? step.parameters : trace.runs[i]?.parameters ?? []).map(esc).join(' · ')}</div>
      ${trace && !write ? '<b>'+ (trace.runs[i] ? (trace.runs[i].success ? '성공 · '+trace.runs[i].rows+'건' : '실패')+' · '+trace.runs[i].ms+' ms' : '미실행') + '</b>' : ''}
      <pre>${esc(step.text)}</pre>
    </section>`).join('');
  return `<details class="card sql" ${status === 'failed' ? 'open' : ''}>
    <summary>${icon('code')} ${trace ? '조회 SQL 실행 내역 및 변경 미리보기' : 'SQL 미리보기'} ${icon('down')}</summary>
    <div class="sql-meta">
      <b>SQL 업무 대상 DB ${esc(sql.database)} · ${esc(sql.environment==='MSSQL'?'MSSQL ReadOnly':sql.environment)} 모드</b> · ${trace ? '서버 '+esc(trace.server)+' · 기본 연결 DB '+esc(trace.database) : sql.environment==='FakeChangeSql' ? '합성 데이터 전용 · 실제 DB 미연결' : sql.environment==='MSSQL Test' ? '독립 테스트 DB · 실행 전 미리보기' : 'Mock은 아래 T-SQL을 실행하지 않습니다.'}
      <div>구성 SHA-256 <code>${esc(sql.version)}</code></div>
    </div>
    <div class="params"><span>@EmpNo <b>${esc(values.empNo)}</b></span><span>@RetireDate <b>${esc(values.retireDate)}</b></span>
      <span>@UserId <b>${esc(values.userId)}</b></span><button id="copy" class="outline">${icon('copy')}변경 SQL 복사</button></div>
    <details class="reads" ${trace ? 'open' : ''}><summary>조회 SQL 3개 ${icon('down')}</summary>${steps(sql.reads, false)}</details>
    ${trace ? '<div class="sql-meta">변경 예정 SQL · 미리보기 전용 · 실행되지 않음</div>' : ''}
    <div class="writes">${steps(sql.writes, true)}</div>
  </details>`;
}

export function render(review, actual) {
  const { status } = review;
  if (status === 'failed') return '<h2>조회 실패 · 확인 필요</h2>'+sqlPanel(review,false);
  const planned = !actual && ['ready','partial','warning'].includes(status);
  return profile(review) +
    counts(actual ?? review.planned, !!actual,planned,status) +
    details(review, planned) + sqlPanel(review, planned || !!actual);
}
