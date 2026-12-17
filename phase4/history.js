import {$,api,esc,toast} from './ui.js';
const names={StoppedBeforeDml:'사전 검증 중단 · 변경 SQL 미실행',CommittedNeedsReview:'DB 변경 완료, 최종 확인 필요',Committed:'퇴사 처리 완료',RolledBack:'변경 실패 및 전체 롤백 확인',Blocked:'실행 차단',Refresh:'데이터 변경 또는 재조회 필요',WarningRequired:'별도 경고 확인 필요',CommittedReadFailed:'DB 변경 완료, 최종 재조회 실패',CommitUnknown:'COMMIT 결과 확인 필요',RollbackUnknown:'ROLLBACK 결과 확인 필요',Interrupted:'중단 · 확인 필요',Requested:'요청 접수',Running:'실행 시작',Validated:'목표 검증',CommitPending:'COMMIT 요청 전',CommitConfirmed:'COMMIT 확인',Manual:'수동 확인',Pending:'확인 필요'};
export const label=s=>names[s]||s;
const date=s=>new Date(s).toLocaleString('ko-KR');
const text=x=>esc(x??'미확인');
const cell=x=>'<td>'+text(x)+'</td>';
const table=(heads,rows)=>`<div class="xscroll"><table><thead><tr>${heads.map(h=>'<th>'+h+'</th>').join('')}</tr></thead><tbody>${rows.map(r=>'<tr>'+r.map(cell).join('')+'</tr>').join('')}</tbody></table></div>`;
const pairs=values=>'<dl class="facts">'+values.map(([k,v])=>'<div><dt>'+k+'</dt><dd>'+text(v)+'</dd></div>').join('')+'</dl>';
let filters={},page=1;

export async function list(environment){
  const el=$('#settings');
  el.innerHTML=`<section class="ledger"><h1>작업 이력</h1><div id="metrics"></div><p>실행 차단은 실행 요청 단계의 차단만 집계합니다. 조회 단계 차단과 확인창 취소는 제외됩니다.</p>
    <form class="card filters"><label>시작일<input type="date" name="from"></label><label>종료일<input type="date" name="to"></label>
    <label>사원번호<input name="employee" placeholder="전체"></label>
    <label>업무명<select name="job"><option value="">전체</option><option>IT 퇴사자 처리</option></select></label>
    <label>환경<select name="environment"><option value="">전체</option><option>${text(environment)}</option></select></label>
    <label>결과<select name="state"><option value="">전체</option>${Object.keys(names).filter(x=>!['WarningRequired','Manual'].includes(x)).map(k=>'<option value="'+k+'">'+names[k]+'</option>').join('')}</select></label>
    <button class="primary">검색</button></form><div id="jobs" class="card"></div></section>`;
  const form=$('.filters');
  for(const [key,val] of Object.entries(filters))form.elements[key].value=val;
  form.onsubmit=e=>{e.preventDefault();page=1;filters=Object.fromEntries([...new FormData(form)].filter(([,v])=>v));fetchPage()};
  async function fetchPage(){
    const jobs=$('#jobs');
    try{
      const {items,totals}=await api('history',{...filters,page});
      if(!jobs.isConnected)return;
      $('#metrics').innerHTML=['전체 실행','성공','롤백','실행 차단','확인 필요'].map((s,i)=>`<div class="card">${s}<b>${totals[i]}</b></div>`).join('');
      jobs.innerHTML=`<div class="xscroll"><table><thead><tr><th>실행 일시</th><th>업무명</th><th>사원번호</th><th>퇴사일</th><th>최종 삭제</th><th>결과</th><th>상세</th></tr></thead><tbody>
      ${items.map(i=>`<tr>${[date(i.at),i.job,i.emp,i.date,i.deleted==null?'미확인':i.deleted+'건'].map(cell).join('')}<td class="${i.pending?'risk':''}">${text(label(i.state))}</td><td><a href="#history/${i.id}">상세 보기</a></td></tr>`).join('')}</tbody></table></div>
      ${items.length?'':'<p>조건에 맞는 작업이 없습니다.</p>'}<div class="pager"><button id="prev" class="outline" ${page<=1?'disabled':''}>이전</button>${page} / ${Math.max(1,Math.ceil(totals[0]/20))}<button id="next" class="outline" ${page*20>=totals[0]?'disabled':''}>다음</button></div>`;
      $('#prev').onclick=()=>{page--;fetchPage()};$('#next').onclick=()=>{page++;fetchPage()}
    }catch(e){jobs.textContent=e.message}
  }
  await fetchPage()
}

export async function detail(id,el){
  const h=await api('history/'+id);
  const q=h.request, sql=q.Sql;
  const end=h.timeline.find(t=>t.detail.Id)?.detail;
  const validation=h.timeline.find(t=>t.stage==='Validated')?.detail;
  const metrics=end?.Measured||validation?.measured||[];
  const verified=end?.Verified||validation?.verified;
  const after=end?.After||validation?.after;
  const rollback=end?.Rollback,commit=end?.Commit||(h.timeline.some(t=>t.stage==='CommitConfirmed')?'Confirmed':h.state==='CommitUnknown'?'Unknown':null);
  const states={Confirmed:'확인',Unknown:'불명확',NotRequested:'요청 안 함'};
  const manual=h.timeline.find(t=>t.stage==='Manual');
  const summary=[['실행 ID',id],['실행자 · Local',q.Scope.Actor],['실행 환경',h.env],['대상',q.Scope.Identity.Server+' / '+q.Scope.Identity.Database],
    ['사원번호',q.Target.EmpNo],['퇴사일',q.Target.RetireDate],['요청',date(q.Requested)],['실행 시작',h.timeline.find(t=>t.stage==='Running')?.at?date(h.timeline.find(t=>t.stage==='Running').at):'미실행'],
    ['종료',end?date(end.Ended):null],['요청 후 소요',end?new Date(end.Ended)-new Date(q.Requested)+' ms':null],
    ['일반 승인 / 별도 경고',q.WarningConfirmed?'확인 / 확인':'확인 / 해당 없음'],['COMMIT / ROLLBACK',(states[commit]||'미확인')+' / '+(states[rollback]||'미확인')],
    ['재실행 제한',h.pending?'제한 중':'이 기록에 의한 제한 없음'],['최종 삭제',h.deleted==null?'미확인':h.deleted+'건'],['실행 사유·오류',end?.Error||(h.state==='Blocked'?'동일 대상 미확정 이력':h.pending?'실제 상태 확인 필요':'없음')]];
  const before=end?.Before||q.Snapshot;
  const values=x=>x?[x.People[0]?.Field025,x.People[0]?.Field026,x.People[0]?.Field029,x.Accounts[0]?.Field093,x.Accounts[0]?.Field092].map(y=>y==null?'NULL':String(y).trim()===''?'공백':y):Array(5).fill('미확인');
  const noDml=['Blocked','StoppedBeforeDml','Refresh'].includes(h.state)||end?.Attempted?.length===0;
  const result=['Hr','Days','Account'].map((key,i)=>[['인사정보 변경','근태 삭제','계정 변경'][i],q.Expected[key],
    metrics.find(m=>m.File===sql.Commands[i].File)?.Affected??(noDml||end&&!end.Attempted.includes(sql.Commands[i].File)?'미실행':'미확인'),verified?.[key],end?.Final && h.state==='Committed'?'정상':noDml?'미실행':rollback==='Confirmed'?'롤백':'미확인']);
  el.innerHTML=`<section class="ledger"><div class="title"><h1>${text(noDml&&h.state==='RolledBack'?'사전 검증 중단 · 변경 SQL 미실행':label(h.state))}</h1><a href="#history">작업 이력 목록</a></div>
    ${end?.HistoryFailed?'<p>중간 기록 오류 · 최종 증거 저장됨</p>':''}
    ${noDml?'<p>변경 SQL 미실행</p>':''}
    ${h.pending?'<p class="read-banner">재실행 제한 중 · 이전 실행의 상태와 근거를 확인하세요.</p>':''}
    <section class="card">${pairs(summary)}</section>
    <section class="card"><h2>변경 건수</h2>${table(['작업','예상','측정 영향 행 수','검증 대상','최종 검증'],result)}
    <p>측정값은 실행 시점의 영향 행 수입니다. 롤백을 확인한 작업의 최종 변경은 0건입니다.</p></section>
    <section class="card"><h2>업무 값</h2>${table(['컬럼','실행 전','커밋 전 검증','최종 조회'],['Field025','Field026','Field029','Field093','Field092'].map((k,i)=>[k,values(before)[i],values(after)[i],values(end?.Final)[i]]))}
    <details><summary>승인 근태 키 · ${q.Snapshot.Days.length}건</summary>${table(['근태일','회사','매장','사원번호'],q.Snapshot.Days.map(d=>[d.Key.Field050,d.Key.Field049,d.Key.Field051,d.Key.Field052]))}</details></section>
    <details class="card"><summary>실행 당시 SQL 원문 · 바인딩 · 해시</summary><p>구성 ${text(sql.Version)}<br>원본 구성 ${text(sql.SourceHash)}</p>
    ${[...sql.Reads,...sql.Commands].map(s=>`<h3>${text(s.File)} · ${sql.Reads.includes(s)?'조회 구성':(end?.Attempted||validation?.attempted)?.includes(s.File)?'실행 시도':end||noDml?'미실행':'시도 여부 미확인'}</h3><p>${text(s.Hash)}<br>${text(s.Parameters.join(' / '))}</p><pre>${text(s.Text)}</pre>`).join('')}
    <h3>변경문 뒤의 고정 계측</h3><pre>${text(sql.Meter)}</pre></details>
    <section class="card"><h2>실행 기록</h2>${h.timeline.map(t=>'<p>'+date(t.at)+' · '+text(label(t.stage))+(t.detail.Previous?' · 이전 '+text(t.detail.Previous):'')+'</p>').join('')}
    ${manual?pairs([['확인자',manual.detail.Actor],['확인 사유',manual.detail.Reason],['확인 근거',manual.detail.Evidence]]):''}
    ${h.pending&&['CommitUnknown','RollbackUnknown','Interrupted','CommittedReadFailed','CommittedNeedsReview'].includes(h.state)?`<form id="verify"><h3>수동 확인</h3><p>원래 실행 결과는 보존되며 재실행 제한만 해제됩니다. 비밀번호나 개인정보를 입력하지 마세요.</p>
    <label>확인 사유<input required name="reason" maxlength="200"></label><label>확인한 DB 상태 및 근거<input required name="evidence" maxlength="500"></label>
    <button class="primary">확인 이력 기록</button></form>`:''}</section></section>`;
  const verify=el.querySelector('#verify');
  if(verify)verify.onsubmit=async e=>{
    e.preventDefault();
    try{await api('history/'+id+'/confirm',Object.fromEntries(new FormData(e.target)));await detail(id,el);toast('확인 기록을 추가했습니다.')}
    catch(err){toast(err.message)}
  };
}
