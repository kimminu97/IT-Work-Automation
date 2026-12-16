import { $, api, esc, icon, modal, setRevision } from './ui.js';
import { start } from './retirement/workflow.js';

const channel = new BroadcastChannel('lab-settings');
const panel = $('#settings');
panel.innerHTML = `
  <div class="title"><h1>환경 설정</h1><a class="outline" href="#retirement">IT 퇴사자 처리 ${icon('right')}</a></div>
  <div class="config">
    <form class="card" id="connection" autocomplete="off">
      <h2>${icon('db')} SQL Server 연결 · 프로그램 계정과 별도</h2>
      <div id="localProfile" hidden>
        <p id="savedState"></p>
        <label id="chooseProfile">접속 정보<select id="source"><option value="saved">저장된 정보 사용</option><option value="manual">직접 입력</option></select></label>
      </div>
      <label id="modeLabel">실행 환경<select name="mode"><option value="Mock">Mock · 가상 데이터</option><option value="MSSQL">MSSQL · 조회 전용</option></select></label>
      <fieldset id="dbFields" disabled>
        <label class="wide">SQL Server 주소<input name="server" required placeholder="인스턴스와 포트는 아래에 별도 입력"></label>
        <label>포트<input type="number" name="port" min="1" max="65535" placeholder="선택 사항"></label>
        <label>인스턴스<input name="instance" placeholder="포트와 택일"></label>
        <label>IT 기본 DB<output id="targetDatabase"></output></label>
        <label>인증 방식<select name="auth"><option value="Windows">Windows 인증</option><option value="Sql">SQL Server 인증</option></select></label>
        <label>로그인 ID<input name="login" autocomplete="off" required></label>
        <label>비밀번호<input type="password" id="dbPassword" autocomplete="new-password" required></label>
        <label>암호화 (Encryption)<select name="encryption" aria-describedby="optionalWarning">
          <option value="Mandatory">필수 (Mandatory)</option>
          <option value="Optional">선택적 (Optional)</option>
        </select></label>
        <label class="trust"><input type="checkbox" name="trustServerCertificate" aria-describedby="trustWarning">서버 인증서 신뢰</label>
        <span class="wide risk" id="optionalWarning" hidden>서버가 암호화를 요구하지 않으면 조회 결과를 포함한 통신이 암호화되지 않을 수 있습니다.</span>
        <span class="wide risk" id="trustWarning" hidden>서버 인증서 검증을 생략하므로 연결하려는 서버의 신원을 확인할 수 없습니다.</span>
        <label>연결 제한 시간 (초)<input name="connectTimeout" type="number" required min="1" max="300"></label>
        <label>명령 제한 시간 (초)<input name="commandTimeout" type="number" required min="1" max="3600"></label>
      </fieldset>
      <p id="authHelp"></p>
      <div id="rememberBox" hidden>
        <label><input type="checkbox" id="remember">DB 접속 정보 기억하기</label>
        <p>회사 보안 정책상 허용된 경우에만 선택하세요. 연결과 스키마 검증이 완료되면 이 Windows 사용자용으로 암호화해 저장하며 기존 정보를 교체합니다.</p>
      </div>
      <p id="memoryHelp">설정은 서버 메모리에서만 유지됩니다. 적용 시 이 로그인 세션 내 모든 탭의 기존 조회와 승인이 무효화됩니다.</p>
      <div class="config-actions"><button class="primary" id="apply">설정 적용</button><button type="button" class="outline" id="releaseDb">DB 연결 해제</button><button type="button" class="outline" id="forget" hidden>저장된 접속 정보 삭제</button></div>
    </form>
    <section class="card">
      <h2>${icon('panel')} 연결 및 스키마 확인</h2>
      <p>연결 테스트, 스키마 확인, 퇴사자 조회는 모두 IT 기본 DB에서 진행합니다.</p>
      <div id="steps" class="config-actions"><button class="outline" id="testConnection">1. 연결 테스트</button><button class="outline" id="checkSchema">2. 스키마 확인</button></div>
      <div id="configStatus" role="status"></div>
      <div id="identity"></div><div id="columns"></div>
    </section>
  </div>`;
const form = $('#connection');
const fields = form.elements;
const password = $('#dbPassword');
const notice = $('#configStatus');
let personal = false;
const saved = () => personal && state?.saved && $('#source').value === 'saved';
let state;
let busy = false;
let updateId = 0;
let dirty = false;

function controls() {
  const mock = fields.mode.value === 'Mock';
  const windows = fields.auth.value === 'Windows';
  const stored = Boolean(saved());
  $('#dbFields').hidden = stored;
  $('#dbFields').disabled = stored || mock || busy;
  $('#optionalWarning').hidden = mock || fields.encryption.value !== 'Optional';
  $('#trustWarning').hidden = mock || !fields.trustServerCertificate.checked;
  $('#rememberBox').hidden = !personal || stored;
  $('#source').disabled = $('#remember').disabled = $('#forget').disabled = busy;
  $('#authHelp').hidden = stored;
  fields.mode.disabled = busy;
  fields.login.disabled = password.disabled = windows;
  $('#apply').disabled = !state || busy;
  $('#testConnection').disabled = busy || dirty || mock || !state;
  $('#checkSchema').disabled = $('#testConnection').disabled || !state?.test;
  $('#authHelp').textContent = mock ? 'Mock에서는 외부 DB에 접속하지 않습니다.' :
    windows ? 'Windows 인증은 이 프로그램의 서버 프로세스를 실행한 Windows 계정을 사용합니다.' :
    '설정을 적용할 때마다 비밀번호를 입력하세요. 적용 후 입력란은 비워집니다.';
}

function show(data, initial = false) {
  state = data;
  setRevision(data.revision);
  const s = data.settings;
  $('#targetDatabase').textContent = data.targetDatabase;
  if (personal) {
    $('#chooseProfile').hidden = $('#forget').hidden = !data.saved;
    $('#savedState').textContent = (data.saved ? '저장된 접속 정보 있음' : '저장된 접속 정보 없음') + ' · 기본 DB LocalDatabase';
    $('#source').value = data.saved ? 'saved' : 'manual';
    $('#remember').checked = false;
  }
  for (const [key,value] of Object.entries(s)) {
    const field = fields.namedItem(key);
    if (field.type === 'checkbox') field.checked = value;
    else field.value = value ?? '';
  }
  password.value = '';
  if (personal) fields.mode.value = 'MSSQL';
  dirty = false;
  const live = s.mode === 'MSSQL';
  $('#connectionState').textContent = live ? data.schema ? 'MSSQL · 조회 준비 완료' : data.test ? 'MSSQL · 연결 확인됨' : 'MSSQL · 연결 미확인' : 'Mock · DB 연결 없음';
  $('.mock').innerHTML = live ? icon('db') + 'MSSQL · 조회 전용' : icon('flask') + 'Mock 모드';
  if (personal && live) $('.mock').textContent = data.schema ? 'MSSQL · 조회 준비 완료' : 'MSSQL · 미연결';
  $('.mock').classList.toggle('live',live);
  start(s.mode,initial);
  const id = data.test?.identity;
  $('#identity').innerHTML = id ? `<dl class="confirm">${[
    ['환경','MSSQL · 연결 성공'],['서버',id.server],['버전',id.version],['기본 연결 DB',id.database],
    ['암호화 설정',s.encryption],['서버 인증서 신뢰',s.trustServerCertificate ? 'True · 검증 생략' : 'False'],
    ['SQL 업무 대상 DB',data.targetDatabase],['연결 소요 시간',data.test.ms+' ms']
  ].map(([label,value])=>`<div><dt>${label}</dt><dd>${esc(value)}</dd></div>`).join('')}</dl>` : '';
  $('#columns').innerHTML = data.schema ? `
    ${data.warning ? '<p class="risk">'+esc(data.warning)+'</p>' : ''}
    <h3>필수 컬럼 9개 확인 완료</h3>
    <div class="schema-table"><table><thead><tr><th>테이블</th><th>컬럼</th><th>자료형</th><th>NULL</th></tr></thead>
    <tbody>${data.schema.map(c => {
      const size = c.length ?? (c.precision != null ? c.precision+','+c.scale : c.timePrecision);
      return `<tr><td>${esc(c.table)}</td><td>${esc(c.column)}</td><td>${esc(c.type)}${size != null ? '('+esc(size === -1 ? 'max' : size)+')' : ''}</td><td>${c.nullable ? '허용' : '불가'}</td></tr>`;
    }).join('')}</tbody></table></div>` : '';
  notice.textContent = live ? data.schema ? '조회 준비 완료' : id ? '연결 성공 · 스키마 확인을 진행하세요.' : '설정 적용 후 연결 테스트를 진행하세요.' : 'Mock 환경에서는 연결 테스트가 필요하지 않습니다.';
  if (personal && !data.schema) notice.textContent = live ? '조회 준비 미완료 · DB 연결을 다시 시도하세요.' : 'Mock 사용 중 · DB 연결을 누르기 전에는 접속하지 않습니다.';
  controls();
}

form.oninput = event => {
  if (['mode','auth'].includes(event.target.name)) password.value = '';
  if (event.target.id === 'source') {
    password.value = '';
    $('#remember').checked = false;
  }
  dirty = true;
  controls();
  notice.textContent = personal ? 'DB 연결을 눌러 연결과 스키마를 확인하세요.' : '변경한 설정을 먼저 적용하세요.';
};

async function submit(path, body, success) {
  const current = ++updateId;
  busy = true;
  controls();
  notice.textContent = '처리 중…';
  try {
    const result = await api(path, body);
    if (current !== updateId) return;
    show(result);
    notice.textContent = success;
  } catch (error) {
    if (current !== updateId) return;
    try {
      const latest = await api('settings');
      if (current === updateId) show(latest);
    } catch { state = null; }
    notice.textContent = error.message;
  } finally {
    if (current === updateId) {
      password.value = '';
      busy = false;
      controls();
      channel.postMessage('refresh');
    }
  }
}

form.onsubmit = event => {
  event.preventDefault();
  if (saved()) return submit('settings/connect',{saved:true},'저장된 정보로 연결했습니다. 조회 준비 완료');
  const settings = {};
  for (const key of Object.keys(state.settings)) {
    const field = fields.namedItem(key);
    if (field.type === 'checkbox') settings[key] = field.checked;
    else settings[key] = field.type === 'number' ? (field.value ? Number(field.value) : null) : field.value.trim();
  }
  if (settings.mode === 'MSSQL' && settings.instance && settings.port) {
    notice.textContent = '포트와 인스턴스 중 하나만 입력하세요.';
    return;
  }
  if (settings.auth === 'Windows') settings.login = '';
  const body = {settings, password:password.value};
  password.value = '';
  if (personal) return submit('settings/connect',{input:body,remember:$('#remember').checked},'연결 및 스키마 확인 완료 · 조회 준비 완료');
  submit('settings',body,'설정을 적용했습니다.');
};
$('#releaseDb').onclick = $('#disconnect').onclick = () => {
  $('#account').open = false;
  $('dialog').close();
  submit('settings/disconnect',{},'DB 접속 정보를 해제하고 Mock으로 전환했습니다.');
};
$('#testConnection').onclick = () => submit('settings/test',{},'연결 성공 · 스키마 확인을 진행하세요.');
$('#checkSchema').onclick = () => submit('settings/schema',{},'스키마 확인 완료 · 사원번호와 퇴사일을 조회하세요.');

$('#forget').onclick = () => modal('저장된 접속 정보를 삭제하시겠습니까?',
  '<p>Windows에 저장한 프로필을 삭제하고 현재 연결을 해제합니다. 다시 연결하려면 접속 정보를 입력해야 합니다.</p>',
  '삭제', () => submit('settings/forget',{confirmed:true},'저장 정보를 삭제하고 Mock으로 전환했습니다.'));

export async function initialize(local) {
  personal = local;
  $('#modeLabel').hidden = $('#memoryHelp').hidden = $('#steps').hidden = local;
  $('#localProfile').hidden = !local;
  if (local) {
    $('#connection h2').textContent = 'SQL Server 연결 · Local';
    $('#apply').textContent = 'DB 연결';
  }
  controls();
  try { show(await api('settings'), true); }
  catch { notice.textContent = '환경 정보를 불러오지 못했습니다. 서버 상태를 확인하세요.'; }
}
channel.onmessage = async () => {
  $('dialog').close();
  show(await api('settings'));
  notice.textContent = '다른 탭에서 설정이 변경되었습니다.';
};
