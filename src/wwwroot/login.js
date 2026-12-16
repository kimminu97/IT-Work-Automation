const form = document.querySelector('form');
const button = form.querySelector('button');
const error = form.querySelector('[role=alert]');
const channel = new BroadcastChannel('lab-auth');
channel.onmessage = () => location.replace('/');
let token;
async function prepare() {
  const res = await fetch('/api/auth/csrf');
  const data = await res.json();
  if (data.signedIn) return location.replace('/');
  token = data.token;
  button.disabled = false;
}
form.onsubmit = async event => {
  event.preventDefault();
  button.disabled = true;
  const body = JSON.stringify({loginId:form.querySelector('#loginId').value,password:form.querySelector('#password').value});
  form.querySelector('#password').value = '';
  try {
    const res = await fetch('/api/auth/login',{method:'POST',headers:{'Content-Type':'application/json','X-CSRF':token},body});
    if (res.ok || res.status === 409) {
      channel.postMessage('login');
      location.replace('/');
      return;
    }
    error.textContent = res.status === 429 ? '요청이 많습니다. 1분 후 다시 시도하세요.' : '로그인할 수 없습니다. ID와 비밀번호를 확인하세요.';
    await prepare();
  } catch { error.textContent = '서버를 확인하고 새로 고치세요.'; }
};
prepare().catch(()=>error.textContent = '서버를 확인하고 새로 고치세요.');
