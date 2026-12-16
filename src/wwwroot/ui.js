const paths = {
  grid: 'M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 14h7v7h-7z',
  panel: 'M4 3.5h16q1.5 0 1.5 1.5v14q0 1.5-1.5 1.5H4q-1.5 0-1.5-1.5V5q0-1.5 1.5-1.5 M9 4v16',
  users: 'M13 8a4 4 0 1 1-8 0 4 4 0 0 1 8 0 M2 21v-1a5 5 0 0 1 5-5h4a5 5 0 0 1 5 5v1 M16 4a4 4 0 0 1 0 8 M18 15q4 1 4 6',
  down:'m6 9 6 6 6-6',right:'m9 6 6 6-6 6',
  sync:'M3 7h17l-4-4 M21 17H4l4 4 M20 7l-4 4 M4 17l4-4',
  db:'M3 6a9 3.5 0 1 0 18 0 9 3.5 0 1 0-18 0v12a9 3.5 0 0 0 18 0V6 M3 12a9 3.5 0 0 0 18 0',
  history:'M3 4v5h5 M3 9a9 9 0 1 1 0 6 M12 7v5l3 2',
  settings:'m10 2-.7 2.4-2 .9L5 4.5 2.5 9l1.8 1.6v2.8L2.5 15 5 19.5l2.3-.8 2 .9L10 22h4l.7-2.4 2-.9 2.3.8 2.5-4.5-1.8-1.6v-2.8L21.5 9 19 4.5l-2.3.8-2-.9L14 2z M15.5 12a3.5 3.5 0 1 1-7 0 3.5 3.5 0 1 1 7 0',
  help:'M22 12a10 10 0 1 1-20 0 10 10 0 1 1 20 0 M9 9a3 3 0 1 1 5 2.2q-2 1.3-2 2.8 M12 17h.01',
  flask:'M9 3h6 M10 3v7L4 19q-1 2 2 2h12q3 0 2-2l-6-9V3 M8 14h8',
  refresh:'M3 4v6h6 M3 10a9 9 0 1 1 1 7',
  layers:'m2 7 10-5 10 5-10 5z M2 12l10 5 10-5 M2 17l10 5 10-5',
  calendar:'M5 5h14q2 0 2 2v12q0 2-2 2H5q-2 0-2-2V7q0-2 2-2 M7 3v4 M17 3v4 M3 10h18',
  search:'M18 10.5a7.5 7.5 0 1 1-15 0 7.5 7.5 0 1 1 15 0 M16 16l5 5',
  userMinus:'M13 7a4 4 0 1 1-8 0 4 4 0 1 1 8 0 M2 21v-1a5 5 0 0 1 5-5h4a5 5 0 0 1 5 5v1 M16 11h6',
  userEdit:'M13 7a4 4 0 1 1-8 0 4 4 0 1 1 8 0 M2 21v-1a5 5 0 0 1 5-5h3 M12 22l1-4 7-7 3 3-7 7z M18 13l3 3',
  trash:'M3 6h18 M9 6V3h6v3 M5 6l1 14q0 1 1 1h10q1 0 1-1l1-14 M10 10v7 M14 10v7',
  lock:'M6 10h12q2 0 2 2v7q0 2-2 2H6q-2 0-2-2v-7q0-2 2-2 M7 10V7a5 5 0 0 1 10 0v3 M12 14v3',
  id:'M4 4h16q2 0 2 2v12q0 2-2 2H4q-2 0-2-2V6q0-2 2-2 M11 10a2.5 2.5 0 1 1-5 0 2.5 2.5 0 1 1 5 0 M5 17q3.5-6 7 0 M15 9h4 M15 14h3',
  arrow:'M3 12h17m-6-6 6 6-6 6',
  info:'M22 12a10 10 0 1 1-20 0 10 10 0 1 1 20 0 M12 11v5 M12 7.5h.01',
  code:'m7 7-5 5 5 5 M17 7l5 5-5 5 M14 4l-4 16',
  copy:'M9 9h12v12H9z M5 15H3V3h12v2',
  check:'m5 12 4 4L19 6', close:'m6 6 12 12 M18 6 6 18'
};
export const icon = name => `<svg class="icon ${name}" viewBox="0 0 24 24" aria-hidden="true"><path d="${paths[name]}"/></svg>`;
export const $ = selector => document.querySelector(selector);
export const esc = value => String(value).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;');
export const format = date => date?.replace(/^(\d{4})(\d{2})(\d{2})$/, '$1-$2-$3');

let timeout;
export function toast(message) {
  clearTimeout(timeout);
  $('#toast').textContent = message;
  $('#toast').hidden = false;
  timeout = setTimeout(() => $('#toast').hidden = true, 3200);
}

export function modal(title, body, action, onConfirm) {
  const dialog = $('dialog');
  dialog.innerHTML = `<div class="modal-title"><h2 id="modalTitle">${title}</h2><button aria-label="닫기" autofocus>${icon('close')}</button></div>
    ${body}
    ${action ? `<div class="modal-actions"><button class="outline">취소</button><button class="danger">${action}</button></div>` : ''}`;
  dialog.onclick = event => {
    const button = event.target.closest('button');
    if (!button) return;
    dialog.close();
    if (button.matches('.danger,[data-no]')) onConfirm(button.dataset.no);
  };
  dialog.showModal();
}

let revision;
export function setRevision(value) { revision = value; }
let csrf;
export async function prepareSession() {
  const data = await api('auth/csrf');
  if (!data.signedIn) { location.replace('/login.html'); throw new Error('로그인이 필요합니다.'); }
  csrf = data.token;
}
export async function api(path, body) {
  const response = await fetch('/api/' + path, body ? {
    method:'POST', headers:{'Content-Type':'application/json','X-CSRF':csrf,...(revision && !/^(users|auth|settings\/disconnect)/.test(path) ? {'X-Lab-Revision':revision} : {})}, body:JSON.stringify(body)
  } : {});
  if (response.status === 401) location.replace('/login.html');
  const data = await response.json().catch(() => null);
  if (!response.ok || !data) throw new Error(data?.error || '요청을 처리할 수 없습니다. 입력값과 서버 상태를 확인하세요.');
  return data;
}
