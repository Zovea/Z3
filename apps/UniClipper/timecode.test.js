const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const ts = require('typescript');

function loadTimecode() {
    const filePath = path.join(__dirname, 'src', 'timecode.ts');
    const source = fs.readFileSync(filePath, 'utf8');
    const javascript = ts.transpileModule(source, {
        compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020 }
    }).outputText;
    const module = { exports: {} };
    const evaluate = new Function('exports', 'module', 'require', '__filename', '__dirname', javascript);
    evaluate(module.exports, module, require, filePath, path.dirname(filePath));
    return module.exports;
}

test('timecode preserves fractional clip boundaries to milliseconds', () => {
    const { formatTimeString } = loadTimecode();
    assert.equal(formatTimeString(0), '00:00:00.000');
    assert.equal(formatTimeString(1.2344), '00:00:01.234');
    assert.equal(formatTimeString(59.9996), '00:01:00.000');
    assert.equal(formatTimeString(3661.125), '01:01:01.125');
});
