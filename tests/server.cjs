const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const crypto = require('node:crypto');
const {spawn,spawnSync} = require('node:child_process');
const {once} = require('node:events');
const base = 'http://localhost:5186';
async function run(test) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(),'lab-session-'));
  const directory = path.join(root,'ITOperationsLab');
  const password = crypto.randomUUID();
  const env = {...process.env, LOCALAPPDATA:root};
  const cwd = path.resolve(__dirname,process.env.LAB_REGRESSION_BUILD==='1'?'../artifacts/Phase42Regression':'../release');
  const exe = path.join(cwd,'OperationsLab.exe');
  let server, output = '';
  async function stop() {
    if (server && server.exitCode === null && server.signalCode === null) {
      const done = once(server,'exit');
      server.kill();
      await done;
    }
  }
  async function start() {
    await stop();
    server = spawn(exe,['--accounts'],{cwd,env,windowsHide:true});
    server.stdout.on('data',s=>output+=s);
    server.stderr.on('data',s=>output+=s);
    for (let i=0;i<100;i++) {
      if (server.exitCode !== null) throw Error('Server failed '+output.slice(-400));
      if (output.includes('Now listening on: '+base)) { output=''; return; }
      await new Promise(r=>setTimeout(r,100));
    }
    throw Error('startup timeout');
  }
  try {
    const helper = path.resolve(__dirname,'bin/Debug/net10.0/OperationsLab.Tests.exe');
    if (spawnSync(helper,['fixture',directory],{env,input:password+'\n',windowsHide:true}).status !== 0)
      throw Error('Build tests first');
    await start();
    await test({password,directory,start,stop,base});
  } finally {
    await stop();
    fs.rmSync(root,{recursive:true,force:true});
  }
}
module.exports = run;
