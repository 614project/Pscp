// Tests for the order in which the client sends edits and requests (`node test/client.js`).
// Runs under plain Node with a stand-in for the `vscode` module and a server that only records messages.
'use strict';

const assert = require('assert');
const Module = require('module');

function anything() {
  return new Proxy(function stub() {}, {
    get: (_, name) => (name === 'then' ? undefined : name === Symbol.toPrimitive ? () => '' : anything()),
    apply: () => anything(),
    construct: () => anything(),
  });
}

const vscodeStub = new Proxy({
  workspace: { getConfiguration: () => ({ get: (_, fallback) => fallback }), textDocuments: [] },
}, {
  get: (target, name) => (name in target ? target[name] : anything()),
});

const originalLoad = Module._load;
Module._load = function load(request, parent, isMain) {
  return request === 'vscode' ? vscodeStub : originalLoad.call(this, request, parent, isMain);
};

const { _PscpClient: PscpClient } = require('../extension.js');

// Longer than the client's debounce, so a message it still wanted to send has been sent.
const settle = () => new Promise((resolve) => setTimeout(resolve, 250));

function createDocument(name, text = '') {
  return { uri: { toString: () => `file:///${name}.pscp` }, languageId: 'pscp', version: 1, text, getText() { return this.text; } };
}

function edit(document, text) {
  document.version++;
  document.text = text;
}

function createClient() {
  const client = new PscpClient({}, { appendLine() {}, append() {} }, { set() {}, delete() {} }, {});
  const sent = [];
  client._setStatus = () => {};
  client.ready = Promise.resolve();
  client.process = { stdin: { writable: true }, kill() {} };
  client._send = (message) => {
    sent.push(message);
    const pending = client.pending.get(message.id);
    if (pending) {
      client.pending.delete(message.id);
      pending.resolve(null);
    }
  };
  return { client, sent };
}

const methods = (sent) => sent.map((message) => message.method);
const textOf = (message) => message.params.contentChanges[0].text;
const complete = (client, document, token) => client.request(
  'textDocument/completion', { textDocument: { uri: document.uri.toString() }, position: { line: 0, character: 3 } }, token);

const tests = {
  async 'a request sends the waiting edit first'() {
    const { client, sent } = createClient();
    const document = createDocument('a', 'xs');
    edit(document, 'xs.');
    await client.didChange(document);
    await complete(client, document);
    assert.deepStrictEqual(methods(sent), ['textDocument/didChange', 'textDocument/completion']);
    assert.strictEqual(textOf(sent[0]), 'xs.');
    assert.strictEqual(sent[0].params.textDocument.version, 2);
    await settle();
    assert.strictEqual(sent.length, 2, 'the edit was sent again when its debounce ended');
  },

  async 'a request in the same tick as the edit still follows it'() {
    const { client, sent } = createClient();
    const document = createDocument('a', 'xs');
    edit(document, 'xs.');
    // The editor does not wait for the change handler before it asks for completions.
    await Promise.all([client.didChange(document), complete(client, document)]);
    assert.deepStrictEqual(methods(sent), ['textDocument/didChange', 'textDocument/completion']);
  },

  async 'several edits before a request go out once, as the latest text'() {
    const { client, sent } = createClient();
    const document = createDocument('a');
    for (const text of ['x', 'xs', 'xs.']) {
      edit(document, text);
      await client.didChange(document);
    }
    await complete(client, document);
    await settle();
    assert.deepStrictEqual(methods(sent), ['textDocument/didChange', 'textDocument/completion']);
    assert.strictEqual(textOf(sent[0]), 'xs.');
    assert.strictEqual(sent[0].params.textDocument.version, 4);
  },

  async 'parallel requests send the edit once'() {
    const { client, sent } = createClient();
    const document = createDocument('a');
    edit(document, 'f(');
    await client.didChange(document);
    await Promise.all([complete(client, document), complete(client, document), complete(client, document)]);
    await settle();
    assert.strictEqual(methods(sent).filter((method) => method === 'textDocument/didChange').length, 1);
    assert.strictEqual(sent[0].method, 'textDocument/didChange');
  },

  async 'an edit after a request waits for its own debounce'() {
    const { client, sent } = createClient();
    const document = createDocument('a');
    edit(document, 'x');
    await client.didChange(document);
    await complete(client, document);
    edit(document, 'xy');
    await client.didChange(document);
    assert.strictEqual(sent.length, 2);
    await settle();
    assert.deepStrictEqual(methods(sent), ['textDocument/didChange', 'textDocument/completion', 'textDocument/didChange']);
    assert.strictEqual(textOf(sent[2]), 'xy');
  },

  async 'edits without a request are still debounced'() {
    const { client, sent } = createClient();
    const document = createDocument('a');
    for (const text of ['x', 'xs']) {
      edit(document, text);
      await client.didChange(document);
    }
    assert.strictEqual(sent.length, 0);
    await settle();
    assert.deepStrictEqual(sent.map(textOf), ['xs']);
  },

  async 'a request leaves the edits of another document waiting'() {
    const { client, sent } = createClient();
    const a = createDocument('a');
    const b = createDocument('b');
    edit(a, 'a');
    edit(b, 'b');
    await client.didChange(a);
    await client.didChange(b);
    await complete(client, a);
    assert.deepStrictEqual(sent.map((message) => message.params.textDocument.uri), ['file:///a.pscp', 'file:///a.pscp']);
    await settle();
    assert.strictEqual(sent.length, 3);
    assert.strictEqual(sent[2].params.textDocument.uri, 'file:///b.pscp');
  },

  async 'a request without a document sends no edit'() {
    const { client, sent } = createClient();
    const document = createDocument('a');
    edit(document, 'x');
    await client.didChange(document);
    await client.request('shutdown', null);
    await client.request('workspace/symbol', { query: '' });
    assert.deepStrictEqual(methods(sent), ['shutdown', 'workspace/symbol']);
    await settle();
    assert.strictEqual(sent.length, 3);
  },

  async 'a cancelled request does not lose the edit'() {
    const { client, sent } = createClient();
    const document = createDocument('a');
    edit(document, 'x');
    await client.didChange(document);
    await assert.rejects(complete(client, document, { isCancellationRequested: true }));
    await settle();
    assert.deepStrictEqual(methods(sent), ['textDocument/didChange']);
  },

  async 'closing a document drops its waiting edit'() {
    const { client, sent } = createClient();
    const document = createDocument('a');
    edit(document, 'x');
    await client.didChange(document);
    await client.didClose(document);
    await settle();
    assert.deepStrictEqual(methods(sent), ['textDocument/didClose']);
  },

  async 'reopening after a close sends only the new text'() {
    const { client, sent } = createClient();
    const document = createDocument('a');
    edit(document, 'old');
    await client.didChange(document);
    await client.didClose(document);
    edit(document, 'new');
    await client.didOpen(document);
    await complete(client, document);
    await settle();
    assert.deepStrictEqual(methods(sent), ['textDocument/didClose', 'textDocument/didOpen', 'textDocument/completion']);
    assert.strictEqual(sent[1].params.textDocument.text, 'new');
  },

  async 'closing one document keeps the edits of another'() {
    const { client, sent } = createClient();
    const a = createDocument('a');
    const b = createDocument('b');
    edit(a, 'a');
    edit(b, 'b');
    await client.didChange(a);
    await client.didChange(b);
    await client.didClose(a);
    await settle();
    assert.deepStrictEqual(sent.map((message) => message.params.textDocument.uri), ['file:///a.pscp', 'file:///b.pscp']);
  },

  async 'a stopped client sends nothing more'() {
    const { client, sent } = createClient();
    const document = createDocument('a');
    edit(document, 'x');
    await client.didChange(document);
    await client.dispose();
    await settle();
    assert.strictEqual(sent.length, 0);
    assert.strictEqual(client.changeTimers.size, 0);
  },
};

(async () => {
  let failures = 0;
  for (const [name, body] of Object.entries(tests)) {
    try {
      await body();
      console.log(`ok   ${name}`);
    } catch (error) {
      failures++;
      console.error(`FAIL ${name}\n${error && error.stack ? error.stack : error}`);
    }
  }

  if (failures > 0) {
    console.error(`${failures} extension client check(s) failed.`);
    process.exit(1);
  }

  console.log('All extension client checks passed.');
})();
