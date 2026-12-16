import { identity, users } from './accounts.js';
import { $, icon, modal } from './ui.js';
import { showActions } from './retirement/workflow.js';
import { initialize } from './settings.js';

document.querySelectorAll('[data-icon]').forEach(node => node.outerHTML = icon(node.dataset.icon));
$('#menu').onclick = () => document.body.classList.toggle('toggle');
$('#shade').onclick = () => document.body.classList.remove('toggle');
$('#group').onclick = () => {
  $('#submenu').hidden = !$('#submenu').hidden;
  $('#group').setAttribute('aria-expanded', !$('#submenu').hidden);
};
$('#help').onclick = () => modal('사용 가이드', `
  <ol>
    <li>테스트 시나리오를 선택하거나 가상 사원번호와 퇴사일을 입력하고 조회합니다.</li>
    <li>인사정보, 근태기록 삭제 대상과 계정 변경 내용을 검토합니다. SQL 미리보기에서 적용 조건을 확인할 수 있습니다.</li>
    <li>하단 체크박스를 선택한 후 퇴사 처리 실행을 누르고 최종 확인합니다.</li>
    <li>결과 건수와 재조회된 현재 값을 확인합니다. 테스트를 반복하려면 Mock 데이터를 초기화하세요.</li>
  </ol><p>위 실행 절차는 Mock 전용이며 조회 결과는 15분간 유효합니다. MSSQL은 환경 설정에서 연결 테스트와 스키마 확인을 거친 뒤 조회만 가능합니다.</p>`);

function navigate() {
  const managing = location.hash === '#users';
  $('#users').hidden = !managing;
  if (managing) users();
  const dashboard = location.hash === '#dashboard';
  const settings = location.hash === '#settings';
  $('#settings').hidden = !settings;
  if (!settings && $('#dbPassword')) $('#dbPassword').value = '';
  $('#dashboard').hidden = !dashboard;
  $('#retirement').hidden = dashboard || settings || managing;
  $('#parent').hidden = dashboard || settings || managing;
  $('#current').textContent = managing ? '사용자 관리' : dashboard ? '대시보드' : settings ? '환경 설정' : 'IT 퇴사자 처리';
  document.title = $('#current').textContent + ' | IT Operations Lab';
  document.querySelectorAll('[data-page]').forEach(a => {
    if (a.dataset.page === (managing ? 'users' : dashboard ? 'dashboard' : settings ? 'settings' : 'retirement')) a.setAttribute('aria-current','page');
    else a.removeAttribute('aria-current');
  });
  showActions(!managing && !dashboard && !settings);
  if (matchMedia('(max-width: 1000px)').matches) document.body.classList.remove('toggle');
  window.scrollTo(0, 0);
}
$('nav').onclick = e => {
  if (e.target.closest('a') && matchMedia('(max-width: 1000px)').matches) document.body.classList.remove('toggle');
};
const personal = await identity();
window.onhashchange = navigate;
navigate();
initialize(personal);
