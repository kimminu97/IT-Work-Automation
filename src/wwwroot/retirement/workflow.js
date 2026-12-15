import { $, api, esc, modal, toast, icon } from '../ui.js';
import { render } from './view.js';

const form = $('#search');
const check = $('#checked');
const execute = $('#execute');
const emp = $('#empNo');
const date = $('#retireDate');
const target = () => ({ empNo: emp.value, retireDate: date.value });
let review;
let busy = false;
let readOnly = false;
let generation = 0;

function message(text, color = '') {
  $('#notice').className = color;
  $('#notice').innerHTML = text ? icon('info') + esc(text) : '';
}

function invalidate(text = '') {
  review = null;
  check.checked = false;
  execute.disabled = true;
  $('footer').hidden = !readOnly || $('#retirement').hidden;
  $('#results').replaceChildren();
  message(text);
}

function display(data, actual) {
  invalidate();
  review = data;
  $('#results').innerHTML = render(data, actual);
  $('footer').hidden = (!readOnly && !data.token) || $('#retirement').hidden;
  if (actual) message('퇴사 처리를 완료하고 재조회로 검증했습니다. Mock 모드로 실제 DB는 변경되지 않았습니다.', 'success');
  else if (data.status === 'failed') message('조회 실패 · ' + data.message, 'warning');
  else if (data.status !== 'ready') message('확인 필요 · ' + data.message, 'warning');
  else if (data.message) message(data.message, data.status === 'completed' ? '' : 'warning');
  else if (!readOnly && data.target.empNo === '9901008') message('롤백 테스트입니다. 계정 변경 단계에서 오류가 발생하도록 설정되어 있습니다.', 'warning');
}

async function run(task) {
  if (busy) return;
  busy = true;
  const controls = [...form.elements, $('#reset'), $('#scenarios'), check, execute];
  controls.forEach(el => el.disabled = true);
  try { await task(); }
  catch (error) {
    invalidate();
    message(error instanceof TypeError ? '서버와 통신하지 못했습니다. 다시 조회해 현재 상태를 확인하세요.' : error.message, 'warning');
  } finally {
    busy = false;
    controls.forEach(el => el.disabled = false);
    execute.disabled = readOnly || !check.checked || !review?.token;
  }
}

async function preview() {
  invalidate('대상자를 조회하고 있습니다.');
  const current = generation;
  const result = await api('retirement/preview', target());
  if (current === generation) display(result);
}

function loadScenario(id) {
  emp.value = id;
  date.value = '2026-03-31';
  return preview();
}

export function start(mode, initial) {
  generation++;
  readOnly = mode === 'MSSQL';
  $('#readOnly').hidden = $('#readFoot').hidden = !readOnly;
  $('.actions label').hidden = $('#reset').hidden = $('#scenarios').hidden = readOnly;
  emp.inputMode = readOnly ? 'text' : 'numeric';
  form.reset();
  invalidate('사원번호와 퇴사일을 입력한 후 조회하세요.');
  if (initial && !readOnly) run(() => loadScenario('9901001'));
}

export function showActions(active) {
  check.checked = false;
  execute.disabled = true;
  $('footer').hidden = !active || (!readOnly && !review?.token);
}

form.oninput = () => invalidate('입력값이 변경되었습니다. 대상자를 다시 조회하세요.');
form.onsubmit = event => {
  event.preventDefault();
  run(preview);
};
$('#clear').onclick = () => {
  form.reset();
  invalidate('사원번호와 퇴사일을 입력한 후 조회하세요.');
  emp.focus();
};
check.onchange = () => execute.disabled = !check.checked || !review?.token || busy;
execute.onclick = () => {
  if (readOnly || !review?.token || !check.checked || busy) return;
  const { target: reviewed, token, planned } = review;
  modal('퇴사 처리를 실행하시겠습니까?', `
    <dl class="confirm"><div><dt>사원번호</dt><dd>${esc(reviewed.empNo)}</dd></div>
    <div><dt>퇴사일</dt><dd>${esc(reviewed.retireDate)}</dd></div>
    <div><dt>근태기록 삭제 예정</dt><dd class="risk">${planned.days}건</dd></div></dl>
    <p>인사정보를 변경하고 IT 계정을 비활성화합니다. Mock 데이터에만 적용됩니다.</p>`,
    '퇴사 처리 실행', () => run(async () => {
      if (review?.token !== token || !check.checked) return;
      const input = target();
      const approval = await api('retirement/approve', {
        target: input, token, version: review.sql.version, confirmed: true
      });
      const receipt = await api('retirement/execute', { target: input, token: approval.token, confirmed: true });
      if (readOnly || review?.token !== token) return;
      display(receipt.current, receipt.actual);
      window.scrollTo(0, 0);
    }));
};

$('#scenarios').onclick = () => run(async () => {
  const items = await api('mock/scenarios');
  modal('테스트 시나리오', `<p>선택한 가상 사원을 2026-03-31 기준으로 조회합니다.</p>
    <div class="choices">${items.map(item => `<button data-no="${item.empNo}">${esc(item.label)}<span>${item.empNo}</span>${icon('right')}</button>`).join('')}</div>`,
    null, id => run(() => loadScenario(id)));
});

$('#reset').onclick = () => modal('Mock 데이터 초기화', '<p>모든 가상 사원을 처음 상태로 되돌립니다. 다른 탭에서 조회한 결과도 무효화됩니다.</p>',
  '초기화', () => run(async () => {
    await api('mock/reset', {});
    await loadScenario('9901001');
    toast('Mock 데이터를 초기화했습니다.');
    window.scrollTo(0, 0);
  }));

$('#results').onclick = async event => {
  if (!event.target.closest('#copy')) return;
  const text = review.sql.writes.map(step => step.text).join('\n');
  try {
    await navigator.clipboard.writeText(text);
    toast('SQL을 복사했습니다.');
  } catch {
    const fallback = document.createElement('textarea');
    fallback.readOnly = true;
    fallback.value = text;
    fallback.className = 'copy-fallback';
    $('.sql textarea')?.remove();
    $('.params').after(fallback);
    fallback.focus();
    fallback.select();
    toast('선택한 SQL을 Ctrl+C로 복사하세요.');
  }
};
