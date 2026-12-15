import { icon, esc, format } from '../ui.js';

const badge = (text, color) => `<span class="badge ${color}">${text}</span>`;

function profile({ target, data, status }) {
  const hr = data.people.length === 1 ? data.people[0] : null;
  const account = data.accounts.length === 1 ? data.accounts[0] : null;
  const fields = [
    ['사원번호', esc(target.empNo)], ['사원명', esc(data.info?.name ?? '—')],
    ['매장명', esc(data.info?.store ?? '—')],
    ['인사 상태', hr?.Field025 === '01' ? badge('재직', 'green') : hr?.Field025 === '71' ? badge('퇴사', 'gray') : '확인 필요'],
    ['퇴사일', esc(format(hr?.Field026) || target.retireDate)],
    ['IT 계정 ID', esc(account?.Field085 ?? '—')],
    ['계정 사용 여부', account?.Field092 === 'Y' ? badge('사용', 'green') : account?.Field092 === 'N' ? badge('미사용','gray') : '확인 필요']
  ];
  return `<section class="card profile">
    <h2>${icon('id')}대상자 기본정보
    ${status === 'ready' ? '<span class="available">' + icon('check') + '처리 가능</span>' : ''}</h2>
    <dl>${fields.map(([key,value]) => `<div><dt>${key}</dt><dd>${value}</dd></div>`).join('')}</dl>
  </section>`;
}

function counts(numbers, done) {
  const cards = [
    ['userEdit','blue','인사정보 변경', numbers.hr],
    ['trash','red','근태기록 삭제', numbers.days],
    ['lock','purple','IT 계정 비활성화', numbers.account]
  ];
  return `<section><h2 class="summary-title">${done ? '처리 결과' : '처리 예정 요약'}</h2>
    <div class="counts">${cards.map(([key,color,title,n]) =>
      `<div class="card ${color}"><span>${icon(key)}</span>${title}<b>${n}</b>건</div>`).join('')}</div></section>`;
}

function table(title, rows, ready) {
  return `<section class="card panel"><h2>${title} ${ready ? '변경 내역' : '현재 값'}</h2>
    <table><thead><tr><th>항목</th><th>컬럼명</th>${ready ? '<th>변경 전</th><th aria-label="변경 방향"></th><th>변경 후</th>' : '<th>현재 값</th>'}</tr></thead>
    <tbody>${rows.map(([label,column,before,after]) => `<tr><td>${label}</td><td class="column">${column}</td>
      <td>${before === '' ? '<span class="muted">—</span>' : esc(before)}</td>
      ${ready ? `<td>${icon('arrow')}</td><td class="after">${after}</td>` : ''}</tr>`).join('')}</tbody></table>
  </section>`;
}

function details({ data, target, status }) {
  const ready = status === 'ready';
  const hr = data.people.length === 1 ? data.people[0] : {};
  const acct = data.accounts.length === 1 ? data.accounts[0] : {};
  const unavailable = '확인 필요';
  const empty = '<span class="empty">빈 문자열</span>';
  const personnel = table('인사정보', [
    ['인사발령코드','Field025',hr.Field025 === '01' ? '01 (재직)' : hr.Field025 === '71' ? '71 (퇴사)' : hr.Field025 ?? unavailable, '71 (퇴사)'],
    ['퇴사일','Field026',format(hr.Field026) ?? unavailable,esc(target.retireDate)],
    ['부서코드','Field029',hr.Field029 ?? unavailable,empty]
  ], ready);
  const account = table('IT 계정', [
    ['소속 부서','Field093',acct.Field093 ?? unavailable,empty],
    ['사용 여부','Field092',acct.Field092 === 'Y' ? 'Y (사용)' : acct.Field092 === 'N' ? 'N (미사용)' : unavailable, 'N (미사용)']
  ], ready);
  const rows = data.days.map(d => `<tr><td>${esc(d.Field052)}</td><td>${format(d.Field050)}</td>
    <td>${ready ? badge('삭제 예정','red') : '처리 제외'}</td></tr>`).join('');
  return `<div class="details"><div>${personnel}${account}</div>
    <section class="card attendance">
      <h2>${ready ? '근태기록 삭제 내역' : '입력일 이후 근태기록'}<span class="total">총 <b>${data.days.length}</b>건</span></h2>
      <div class="scroll">
        <table><thead><tr><th>사원번호</th><th>근태일자</th><th>처리 상태</th></tr></thead>
        <tbody>${rows || '<tr><td colspan="3">삭제할 근태기록이 없습니다.</td></tr>'}</tbody></table>
      </div>
      <p>${icon('info')}퇴사일 당일 및 이전 근태기록은 유지됩니다.</p>
    </section></div>`;
}

function sqlPanel({ sql, planned, status }) {
  const values = sql.bindings;
  const counts = [planned.hr, planned.days, planned.account];
  const steps = (items, write) => items.map((step, i) => `
    <section class="statement">
      <h3>${i+1}. ${esc(step.file)} <span>${esc(step.table)}</span>
        ${write ? `<strong class="${i === 1 ? 'risk' : ''}">${status === 'ready' ? '예상 ' + counts[i] + '건' : '실행 대상 아님'}</strong>` : ''}
      </h3>
      <div class="binding">${step.parameters.map(esc).join(' · ')}</div>
      <pre>${esc(step.text)}</pre>
    </section>`).join('');
  return `<details class="card sql">
    <summary>${icon('code')} SQL 미리보기 ${icon('down')}</summary>
    <div class="sql-meta">
      <b>${esc(sql.database)} · ${esc(sql.environment)} 모드</b> · Mock은 아래 T-SQL을 실행하지 않습니다.
      <div>구성 SHA-256 <code>${esc(sql.version)}</code></div>
    </div>
    <div class="params"><span>@EmpNo <b>${esc(values.empNo)}</b></span><span>@RetireDate <b>${esc(values.retireDate)}</b></span>
      <span>@UserId <b>${esc(values.userId)}</b></span><button id="copy" class="outline">${icon('copy')}변경 SQL 복사</button></div>
    <details class="reads"><summary>조회 SQL 3개 ${icon('down')}</summary>${steps(sql.reads, false)}</details>
    <div class="writes">${steps(sql.writes, true)}</div>
  </details>`;
}

export function render(review, actual) {
  const { status } = review;
  if (status === 'missing') return '';
  return profile(review) +
    (actual || status === 'ready' ? counts(actual ?? review.planned, !!actual) : '') +
    details(review) + sqlPanel(review);
}
