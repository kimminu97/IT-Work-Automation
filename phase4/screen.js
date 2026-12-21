import {identity} from './accounts.js';
import {$,api,esc,icon,modal,toast,setRevision} from './ui.js';
import {render} from './retirement/view.js';
import {list,detail,label} from './history.js';

document.head.insertAdjacentHTML('beforeend','<link rel="stylesheet" href="/phase.css">');
$('[data-icon=history]').parentElement.outerHTML='<a data-page="history" href="#history"><i data-icon="history"></i>작업 이력</a>';
document.querySelectorAll('[data-icon]').forEach(n=>n.outerHTML=icon(n.dataset.icon));
for(const el of ['[data-page=settings]','[data-page=dashboard]','#disconnect']) $(el).hidden=true;
await identity();
const config=await api('test');
const sqlTest=config.environment==='MSSQL Test';
$('.aside-end b').textContent='Phase 4-4A 테스트';
$('.mock').textContent=config.environment+' · 테스트 전용';
$('#readOnly').innerHTML=sqlTest?'<strong>[TEST] 전용 MSSQL 테스트 환경 · 독립 SQL Server 테스트</strong>'+esc(config.server)+' / '+esc(config.database)+' · 합성 데이터에 실제 변경이 반영됩니다.':'<strong>합성 데이터 전용</strong>fixture / LocalDatabase · 실제 SQL Server에 연결하지 않습니다. 테스트 시나리오를 선택하세요.';
$('#readOnly').hidden=false;
$('#reset').textContent='테스트 초기화';
$('#menu').onclick=()=>document.body.classList.toggle('toggle');
$('#shade').onclick=()=>document.body.classList.remove('toggle');
$('#group').onclick=()=>$('#submenu').hidden=!$('#submenu').hidden;
$('#help').onclick=()=>modal('테스트 안내',sqlTest?'<p>독립 테스트 인스턴스에서 실제 변경 SQL을 실행합니다. 초기화는 호스트 종료 후 전용 설치 계정으로 수행하세요. 이력은 보존됩니다.</p>':'<p>시나리오를 고르고 변경 내역을 검토한 뒤 승인하세요. 초기화하면 이 세션의 가상 업무 데이터만 복원됩니다. 작업 이력과 미확정 차단은 재시작 후에도 유지됩니다.</p>');
let revision=config.revision,review,busy=false;
setRevision(revision);
const form=$('#search'), check=$('#checked'), exec=$('#execute'), notice=$('#notice');
const target=()=>({empNo:$('#empNo').value,retireDate:$('#retireDate').value});
function say(text,kind='warning'){notice.className=kind;notice.textContent=text}
function update(){
  for(const el of [...form.elements,$('#reset'),$('#scenarios')]) el.disabled=busy;
  check.disabled=busy||!review?.view.token;
  exec.disabled=check.disabled||!check.checked;
  $('footer').hidden=$('#retirement').hidden||!review;
}
async function task(fn){
  if(busy)return;
  busy=true; update();
  try{await fn()}catch(e){clear();say(e.message)}finally{busy=false;update()}
}
function clear(){
  review=null;check.checked=false;$('#results').replaceChildren();update()
}
function cancel(){
  const token=review?.view.token;
  clear();
  say('승인을 취소했습니다. 다시 조회하세요.');
  if(token)api('test/cancel',{token}).catch(()=>say('서버 취소 확인 실패 · 새로 조회하세요.'));
}
async function inspect(){
  clear();say('조회 중입니다.','');
  const r=await api('test/inspect',{target:target(),revision});
  if(!r.view)throw Error('조회 실패 · 확인 필요 · '+(r.error||label(r.state)));
  review=r;
  const v=r.view;
  $('#results').innerHTML=render(v);
  say(r.state==='Ready'?'테스트 실행 가능 · 변경 예정 내역을 확인하세요.':
    (r.state==='Blocked'?'퇴사 처리를 실행할 수 없습니다. ':'')+v.message,r.state==='Ready'?'success':'warning');
  if(r.blocks.length>1){
    const list=document.createElement('ul');
    for(const block of r.blocks){
      const item=document.createElement('li');
      item.textContent=block.message;
      item.dataset.reason=block.code;
      list.append(item);
    }
    notice.replaceChildren('실행 차단 사유 '+r.blocks.length+'건',list);
  }
  if(v.status==='completed')say(v.message,'success');
  if(r.blocks.some(b=>b.code==='DateMismatch'))notice.append(' 기존 '+v.data.people[0].Field026+' · 입력 '+v.target.retireDate+' · 기존 퇴사일 확인 후 다시 조회하세요.');
  if(r.duplicates.length){
    notice.insertAdjacentHTML('beforeend','<button class="outline" id="duplicates">근태기록 중복 상세</button>');
    $('#duplicates').onclick=()=>duplicates(r)
  }
  const sql=r.executionSql;
  $('#copy').onclick=()=>copy(v.sql.writes.map(s=>s.text).join('\n'));
  $('#copy').insertAdjacentHTML('afterend','<button type="button" id="copy-execution" class="outline">변경·검증 SQL 복사</button>');
  $('#copy-execution').onclick=()=>copy(sql.commands.map(s=>s.text+sql.meter).join('\nGO\n'));
  $('#results').insertAdjacentHTML('beforeend',`<details class="panel"><summary>변경 SQL 실행 구성 및 파라미터</summary>
    <p>복사본에는 프로그램 내부 트랜잭션 로직과 파라미터 선언이 포함되지 않습니다.</p>
    <p>각 업무 SQL 직후에 고정 검증 SQL을 실행하여 영향 행 수와 트랜잭션 상태 및 중첩 수준을 확인합니다.</p>
    ${sql.commands.map(s=>`<h3>${esc(s.file)} · 업무 SQL 원문</h3><pre>${esc(s.text)}</pre>
      <h4>바인딩 값과 SQL 타입</h4><pre>${esc(s.parameters.join('\n'))}</pre>
      <h4>고정 검증 SQL</h4><pre>${esc(sql.meter.trimStart())}</pre>`).join('')}</details>`);
}
async function copy(text){
  try{await navigator.clipboard.writeText(text);toast('SQL을 복사했습니다.')}
  catch{toast('복사 권한을 확인하고 SQL을 직접 선택하세요.')}
}
function duplicates(r){
  const v=r.view;
  modal('근태기록 중복 발견',`<p>${esc(r.blocks.find(b=>b.code==='DuplicateDay').message)}</p>
    <p>${esc(v.target.empNo)} · ${esc(v.employeeName||'미확인')} · 전체 ${v.planned.days}건 · 중복 ${r.duplicates.length}일</p>
    <p>${r.duplicates.map(d=>esc(d.date)+' · '+d.count+'건').join(' / ')}</p>
    <table><thead><tr><th>근태일자</th><th>회사코드</th><th>매장코드</th><th>사원번호</th></tr></thead>
    <tbody>${r.duplicates.flatMap(d=>d.keys.map(k=>'<tr>'+[k.Field050,k.Field049,k.Field051,k.Field052].map(x=>'<td>'+esc(x)+'</td>').join('')+'</tr>')).join('')}</tbody></table>
    ${r.diagnostic?'<p>SSMS 진단용 SELECT · 프로그램 실행 안 함</p><pre>'+esc(r.diagnostic)+'</pre><button class="outline" id="diagnose">진단 SELECT 복사</button>':'<p>진단 SQL 생성 불가</p>'}`);
  if($('#diagnose'))$('#diagnose').onclick=e=>{e.stopPropagation();copy(r.diagnostic)}
}
function ask(title,body,button,next){
  const dlg=$('dialog');
  modal(title,body,button,()=>{});
  dlg.oncancel=()=>cancel();
  dlg.onclick=e=>{
    const b=e.target.closest('button'); if(!b)return;
    dlg.oncancel=null;dlg.close();
    if(b.matches('.danger'))next();else cancel()
  };
  dlg.addEventListener('close',()=>{if(!dlg.open)dlg.oncancel=null},{once:true})
}
exec.onclick=()=>{
  if(exec.disabled||busy)return;
  const r=review,v=r.view,p=v.planned;
  const info=`<p><b>${esc(v.target.empNo)} · ${esc(v.employeeName||'미확인')}</b><br>입력 퇴사일 ${esc(v.target.retireDate)} · 근태 삭제 ${p.days}건<br>인사정보 변경 ${p.hr}건 · IT 계정 변경 ${p.account}건<br>${esc(config.environment)} · ${esc(r.server)} / ${esc(r.database)}</p>`;
  ask('퇴사 처리를 실행하시겠습니까?',info,'퇴사 처리 실행',()=>{
    if(r.state!=='WarningRequired')return execute(r,false);
    ask('이미 퇴사 처리된 직원입니다.',`<p>해당 직원은 이미 퇴사 처리되어 있으나 퇴사일 이후 근태기록이 존재합니다. 기존 퇴사 처리 SQL을 그대로 실행하시겠습니까?</p>${info}
      <p>현재 인사발령코드 ${esc(v.data.people[0].Field025)} · 현재 인사발령일 ${esc(v.data.people[0].Field026)}<br>인사정보 및 계정 UPDATE도 함께 실행됩니다.</p>`,'그대로 실행',()=>execute(r,true))
  })
};
// Poll only this authenticated session's execution. A lost response never implies a rollback.
function watch(id){
  let ended=false, timer, previous;
  async function poll(){
    try{
      const {stage}=await api('test/progress/'+id);
      if(ended)return;
      if(stage && stage!==previous){
        previous=stage;
        if(stage==='Waiting'){
          say('실행 대기 중 · 실행 권한을 기다리고 있습니다. 최대 30초 안에 권한을 얻으면 데이터를 다시 확인합니다. ','');
          const button=document.createElement('button');
          button.type='button';button.className='outline';button.id='cancelWait';button.textContent='대기 취소';
          button.onclick=async()=>{
            button.disabled=true;
            try{
              const r=await api('test/cancel-wait',{id});
              if(!ended && r.cancelled)say('대기 취소 요청 중','');
            }catch{if(!ended)button.disabled=false}
          };
          notice.append(button);
        }else if(stage==='Checking')say('실행 전 재검증 중 · '+id,'');
        else if(stage==='Processing')say('처리 중 · '+id,'');
      }
    }catch{ /* The execute response and durable history determine the outcome. */ }
    if(!ended)timer=setTimeout(poll,250);
  }
  timer=setTimeout(poll,40);
  return ()=>{ended=true;clearTimeout(timer)};
}
function execute(r,warningConfirmed){
  if(review!==r||!check.checked)return;
  task(async()=>{
    const input={target:target(),revision};
    const a=await api('test/approve',{...input,token:r.view.token,confirmed:true,warningConfirmed});
    clear();
    if(!a.token)return say(label(a.state)+' · 다시 조회하세요.');
    const id=a.executionId;
    say('실행 요청 중 · '+id,'');
    const stop=watch(id);
    window.scrollTo(0,0);
    let result;
    try{result=await api('test/execute',{...input,token:a.token})}
    catch{say('결과 확인 필요 · 응답을 확인하지 못했습니다. 재실행하지 말고 작업 이력을 확인하세요. 실행 ID '+id);return}
    finally{stop()}
    const blocked={WaitCancelled:'대기를 취소했습니다.',WaitTimeout:'실행 대기 제한 30초가 지났습니다.',
      Expired:'승인이 만료되었습니다.',InvalidSession:'세션 또는 연결 설정이 변경되었습니다.',Stale:'승인 또는 조회 데이터가 변경되었습니다.'};
    if(blocked[result.error]&&!result.dmlAttempted){
      say('실행 차단 · '+blocked[result.error]+' 다시 조회한 후 실행하세요. 변경 SQL 미실행 · '+id);
      return;
    }
    const extra=result.error==='Pending'?'선행 작업의 미확정 이력을 먼저 확인하세요.':result.error==='HistoryFailure'?'필수 이력 저장 실패':result.guidance||'';
    const outcome=!result.dmlAttempted?'변경 SQL 미실행 · '+(result.state==='RolledBack'?'사전 검증 중단':label(result.state)):label(result.state);
    const status=result.finalHistoryFailed||result.guidance?'결과 확인 필요':result.state==='Committed'?'처리 완료':result.rollback==='Confirmed'?'롤백 완료':'실행 차단';
    say(status+' · '+outcome+' · '+id+' '+extra+(result.finalHistoryFailed?' 최종 기록 실패 · 이력과 DB 확인 필요':result.historyFailed?' 중간 기록 오류 · 최종 증거 저장됨':''),result.state==='Committed'&&!result.historyFailed?'success':'warning');
    if(result.finalHistoryFailed){
      $('#results').textContent='COMMIT '+result.commit+' / ROLLBACK '+result.rollback+' · 측정 '+result.measured.map(m=>m.file+' '+m.affected).join(', ');
      return
    }
    if(result.id===id && (result.error!=='HistoryFailure'||result.rollback==='Confirmed')){
      try{await detail(id,$('#results'))}catch{notice.append(' 이력에서 실행 ID로 확인하세요.')}
    }
    window.scrollTo(0,0)
  })
}
check.onchange=update;
form.oninput=()=>{if(review)cancel()};
form.onsubmit=e=>{e.preventDefault();task(inspect)};
$('#clear').onclick=()=>{cancel();form.reset()};
$('#scenarios').onclick=()=>modal('합성 데이터 선택',`<div class="choices">${config.scenarios.map((s,i)=>`<button data-no="${esc(config.numbers[i])}">${esc(s)}<span>${esc(config.numbers[i])}</span></button>`).join('')}</div>`,null,id=>task(()=>load(id)));
function load(id){$('#empNo').value=id;$('#retireDate').value='2026-03-31';return inspect()}
$('#reset').onclick=()=>task(async()=>{
  clear();revision=(await api('test/reset',{})).revision;setRevision(revision);
  await load('9901001');toast('가상 데이터만 초기화했습니다.')
});
async function navigate(){
  const history=location.hash.startsWith('#history');
  $('#retirement').hidden=history;$('#settings').hidden=!history;
  $('#parent').hidden=history;
  $('#current').textContent=history?'작업 이력':'IT 퇴사자 처리';
  document.title='[테스트] '+$('#current').textContent;
  $('#reset').hidden=history||!config.canReset;
  for(const a of document.querySelectorAll('[data-page]')){
    if(a.dataset.page===(history?'history':'retirement'))a.setAttribute('aria-current','page');else a.removeAttribute('aria-current')
  }
  update();window.scrollTo(0,0);
  if(history){
    if(!review)$('#results').replaceChildren();
    const id=location.hash.split('/')[1];
    try{if(id && /^[a-f0-9-]{36}$/.test(id))await detail(id,$('#settings'));else await list(config.environment)}
    catch(e){$('#settings').textContent=e.message}
  }else $('#settings').replaceChildren();
}
window.onhashchange=navigate;
await navigate();
if(!$('#retirement').hidden)task(()=>load('9901001'));
