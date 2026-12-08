// Smoke test for the protocol-to-VS Code converters in extension.js.
// Runs under plain Node (`node test/smoke.js`) with a minimal stand-in for the `vscode` module.
'use strict';

const assert = require('assert');
const Module = require('module');

class Position { constructor(line, character) { this.line = line; this.character = character; } }
class Range { constructor(start, end) { this.start = start; this.end = end; } }
class MarkdownString { constructor(value) { this.value = value; } }
class CompletionItem { constructor(label, kind) { this.label = label; this.kind = kind; } }
class SnippetString { constructor(value) { this.value = value; } }
class TextEdit { constructor(range, newText) { this.range = range; this.newText = newText; } }
class Hover { constructor(contents, range) { this.contents = contents; this.range = range; } }
class InlayHint { constructor(position, label, kind) { this.position = position; this.label = label; this.kind = kind; } }
class InlayHintLabelPart { constructor(value) { this.value = value; } }

const vscodeStub = new Proxy({
  Position,
  Range,
  MarkdownString,
  CompletionItem,
  SnippetString,
  TextEdit,
  Hover,
  InlayHint,
  InlayHintLabelPart,
  InlayHintKind: { Type: 1, Parameter: 2 },
  CompletionItemTag: { Deprecated: 1 },
}, {
  // Enum-like members the converters touch (CompletionItemKind.X, ...) resolve to stable stand-ins.
  get(target, name) {
    if (name in target) {
      return target[name];
    }

    return new Proxy({}, { get: (_, member) => `${String(name)}.${String(member)}` });
  },
});

const originalLoad = Module._load;
Module._load = function load(request, parent, isMain) {
  return request === 'vscode' ? vscodeStub : originalLoad.call(this, request, parent, isMain);
};

const { _converters: c } = require('../extension.js');
let failures = 0;

function check(name, body) {
  try {
    body();
    console.log(`ok   ${name}`);
  } catch (error) {
    failures++;
    console.error(`FAIL ${name}\n${error && error.stack ? error.stack : error}`);
  }
}

check('fromMarkupContent', () => {
  assert.strictEqual(c.fromMarkupContent(undefined), undefined);
  assert.strictEqual(c.fromMarkupContent('plain'), 'plain');
  assert.strictEqual(c.fromMarkupContent({ kind: 'plaintext', value: 'p' }), 'p');
  assert.ok(c.fromMarkupContent({ kind: 'markdown', value: 'm' }) instanceof MarkdownString);
});

check('fromInlayHints with tooltips', () => {
  const hints = c.fromInlayHints([
    { position: { line: 0, character: 0 }, label: ': int', kind: 1, tooltip: { kind: 'markdown', value: 'tip' } },
    {
      position: { line: 1, character: 2 },
      label: [{ value: 'n:', tooltip: 'part tip' }],
      kind: 2,
    },
  ]);
  assert.strictEqual(hints.length, 2);
  assert.ok(hints[0].tooltip instanceof MarkdownString);
  assert.strictEqual(hints[0].tooltip.value, 'tip');
  assert.strictEqual(hints[1].kind, 2);
  assert.strictEqual(hints[1].label[0].tooltip, 'part tip');
});

check('fromCompletionList', () => {
  const items = c.fromCompletionList({
    items: [
      { label: 'foo', kind: 3, documentation: { kind: 'markdown', value: 'doc' }, insertText: 'foo($1)', insertTextFormat: 2 },
      { label: 'bar', documentation: 'plain doc', tags: [1] },
    ],
  });
  assert.strictEqual(items.length, 2);
  assert.ok(items[0].documentation instanceof MarkdownString);
  assert.ok(items[0].insertText instanceof SnippetString);
  assert.strictEqual(items[1].documentation, 'plain doc');
  assert.deepStrictEqual(items[1].tags, [1]);
  assert.deepStrictEqual(c.fromCompletionList(null), []);
});

check('fromHover', () => {
  const hover = c.fromHover({ contents: { kind: 'markdown', value: '`int`' } });
  assert.ok(hover);
});

if (failures > 0) {
  console.error(`${failures} extension smoke check(s) failed.`);
  process.exit(1);
}

console.log('All extension smoke checks passed.');
