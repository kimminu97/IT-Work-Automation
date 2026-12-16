import { $, api, esc, modal, toast, prepareSession } from './ui.js';

const channel = new BroadcastChannel('lab-auth');
channel.onmessage = () => location.replace('/');
const leave = () => {
  channel.postMessage('logout');
  location.replace('/login.html');
};
const secret = '<label>새 프로그램 비밀번호 (12~128자)<input type="password" name="password" autocomplete="new-password" minlength="12" maxlength="128" required></label>';
const display = '<label>표시 이름<input name="display" maxlength="48" required></label>';
const manager = '<label><input type="checkbox" name="manager"> 계정 관리 담당자</label>';
let me;

function edit(title, fields, save) {
  modal(title, '<form method="post" class="account-form">'+fields+'<p role="alert"></p><button class="primary">저장</button></form>');
  const dialog = $('dialog');
  const form = $('dialog form');
  dialog.onclick = e => { if (e.target.closest('.modal-title button')) dialog.close(); };
  dialog.onclose = () => form.reset();
  form.onsubmit = async event => {
    event.preventDefault();
    const data = Object.fromEntries(new FormData(form));
    form.querySelectorAll('[type=checkbox]').forEach(el=>data[el.name] = el.checked);
    form.querySelectorAll('[type=password]').forEach(el=>el.value = '');
    const button = form.querySelector('button');
    button.disabled = true;
    try {
      await save(data);
      dialog.close();
      toast('저장했습니다.');
    } catch (e) { form.querySelector('[role=alert]').textContent = e.message; }
    finally { button.disabled = false; }
  };
  return form.elements;
}

export async function identity() {
  await prepareSession();
  me = await api('auth/me');
  $('#changePassword').hidden = me.local;
  $('#who').textContent = me.display;
  $('#accountName').textContent = me.local ? 'Local · 개인용 실행' : me.display+' · '+me.login;
  $('[data-page=users]').hidden = !me.manager;
  document.addEventListener('click', e=>{ if (!e.target.closest('#account')) $('#account').open = false; });
  $('#logout').onclick = async () => {
    try { await api('auth/logout',{}); leave(); } catch (e) { toast(e.message); }
  };
  $('#changePassword').onclick = () => {
    $('#account').open = false;
    edit('프로그램 비밀번호 변경',
      '<label>현재 비밀번호<input type="password" name="current" autocomplete="current-password" required></label>'+secret+
      '<p>변경하면 이 계정의 모든 세션이 종료됩니다.</p>',
      async data=>{ await api('auth/password',data); leave(); });
  };
  addEventListener('pageshow', e=>{ if (e.persisted) location.reload(); });
  setInterval(async ()=>{
    try { if ((await api('auth/me')).id !== me.id) location.reload(); }
    catch { document.body.replaceChildren(); location.replace('/login.html'); }
  },60000);
  return me.local;
}

export async function users() {
  if (!me?.manager) { location.hash = 'dashboard'; return; }
  try {
    const rows = await api('users');
    const logs = await api('users/audit');
    const name = id => esc(rows.find(row=>row.id === id)?.login || '—');
    const labels = {login:'로그인',logout:'로그아웃',initialize:'최초 등록',create:'계정 추가',
      'enable/edit':'활성·수정',disable:'사용 중지',reset:'암호 초기화',password:'암호 변경',
      'db-test':'DB 연결 테스트',disconnect:'DB 연결 해제',unauthenticated:'미인증 접근',
      forbidden:'권한 부족','login-limit':'로그인 제한'};
    $('#users').innerHTML = `
      <div class="title"><h1>프로그램 사용자 관리</h1><button id="addUser" class="primary">사용자 추가</button></div>
      <p>SQL Server 계정과 별도로 관리합니다. 업무 권한은 모든 사용자에게 동일합니다.</p>
      <div class="card roster">${rows.map((r,i)=>`<div>
        <strong>${esc(r.display)} · ${esc(r.login)}</strong>
        <span>${r.manager?'계정 관리 담당자':'사용자'} · ${r.enabled?'사용 중':'중지'}</span>
        <button class="outline" data-edit="${i}">수정</button>
        ${r.id === me.id?'':`<button class="outline" data-password="${i}">비밀번호 초기화</button>`}
      </div>`).join('')}</div>
      <div class="title"><h2>보안 활동 이력 · 최근 100건</h2><button class="outline" id="reloadLog">새로고침</button></div>
      <div class="card activity"><table><thead><tr><th>시간</th><th>사용자</th><th>활동</th><th>대상</th><th>결과</th></tr></thead>
      <tbody>${logs.map(l=>`<tr><td>${new Date(l.time).toLocaleString()}</td><td>${name(l.actor)}</td>
      <td>${esc(labels[l.event] || l.event)}</td><td>${name(l.target)}</td><td>${l.success?'성공':'실패'}</td></tr>`).join('')}</tbody></table></div>`;
    $('#reloadLog').onclick = users;
    $('#addUser').onclick = () => edit('프로그램 사용자 추가',
      '<label>사용자 ID (영문, 숫자, . _ -)<input name="loginId" maxlength="40" required></label>'+display+secret+manager,
      async data=>{ await api('users',data); await users(); });
    document.querySelectorAll('[data-edit]').forEach(button=>button.onclick = () => {
      const row = rows[button.dataset.edit];
      const fields = edit('계정 수정 · '+esc(row.login),display+manager+
        '<label><input type="checkbox" name="enabled"> 사용 가능</label>',async data=>{
          await api('users/'+row.id,data);
          if (row.id === me.id) location.reload();
          else await users();
        });
      fields.display.value = row.display;
      fields.manager.checked = row.manager;
      fields.enabled.checked = row.enabled;
    });
    document.querySelectorAll('[data-password]').forEach(button=>button.onclick = () => {
      const row = rows[button.dataset.password];
      edit('비밀번호 초기화 · '+esc(row.login),secret,async data=>{
        await api('users/'+row.id+'/reset',data);
        await users();
      });
    });
  } catch (e) { toast(e.message); }
}
