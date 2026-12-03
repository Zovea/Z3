const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { spawnSync } = require('child_process');
const { FFMPEG } = require('./local_media');

test('production Electron routes separate sources and Ctrl+R restores every window', async () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'uniclipper-windows-test-'));
    // Preserve the tested production bytes off-cloud across the relaunch.
    const application = path.join(dir, 'application');
    fs.mkdirSync(application);
    const runtimeFiles = require('./package.json').build.files.filter(file => !file.includes('*'));
    for (const file of [...runtimeFiles, 'electron_windows_probe.js']) fs.copyFileSync(path.join(__dirname,file),path.join(application,file));
    fs.cpSync(path.join(__dirname,'dist'),path.join(application,'dist'),{recursive:true});
    const run = (exe, args) => spawnSync(exe, args, { cwd:__dirname, windowsHide:true, encoding:'utf8', timeout:22000,
        env:Object.fromEntries(Object.entries(process.env).filter(([key]) => key !== 'ELECTRON_RUN_AS_NODE')) });
    const fixture = run(FFMPEG, ['-hide_banner','-loglevel','error','-f','lavfi','-i','color=c=black:s=160x90:r=15','-t','2','-c:v','libx264','-pix_fmt','yuv420p','-movflags','+faststart','-y',path.join(dir,'first.mp4')]);
    assert.equal(fixture.status,0, fixture.stderr);
    fs.copyFileSync(path.join(dir,'first.mp4'),path.join(dir,'second.mp4'));
    const initial = spawnSync(require('electron'), [path.join(application,'electron_windows_probe.js'),dir,'--mute-audio','--disable-gpu'], {
        cwd:__dirname, windowsHide:true, stdio:'ignore', timeout:22000,
        env:Object.fromEntries(Object.entries(process.env).filter(([key]) => key !== 'ELECTRON_RUN_AS_NODE')) });
    assert.equal(initial.status,0,String(initial.error || 'Native launch failed; evidence: '+dir));
    const resultPath = path.join(dir,'result.json');
    const deadline = Date.now() + 22000;
    while (!fs.existsSync(resultPath) && Date.now()<deadline) await new Promise(r => setTimeout(r,100));
    assert.ok(fs.existsSync(resultPath),'native relaunch did not produce a receipt; evidence: '+dir);
    const receipt = JSON.parse(fs.readFileSync(resultPath));
    assert.equal(receipt.ok,true,JSON.stringify(receipt));
    console.log('Native multi-window acceptance:',JSON.stringify({ ...receipt, evidence:dir }));
});
