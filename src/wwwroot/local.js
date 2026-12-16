(async () => {
  let key = location.hash.slice(1);
  history.replaceState(null, '', '/local.html');
  try {
    const state = await (await fetch('/api/auth/csrf')).json();
    if (state.signedIn) return location.replace('/');
    if (/^[0-9A-F]{64}$/.test(key)) {
      const response = await fetch('/api/auth/local', {
        method:'POST', headers:{'Content-Type':'application/json','X-CSRF':state.token},
        body:JSON.stringify({key})
      });
      if (response.ok) return location.replace('/');
    }
  } catch { /* Show the same recovery steps for all launch failures. */ }
  finally { key = ''; }
  const recover = () => {
    document.querySelector('[role=status]').textContent =
      '실행 인증이 필요합니다. 서버 콘솔에서 Ctrl+C로 종료한 뒤 Start.cmd를 다시 실행하세요. 자동으로 열린 창에서 60초 이내에 인증됩니다.';
  };
  if (document.readyState === 'loading') addEventListener('DOMContentLoaded',recover);
  else recover();
})();
