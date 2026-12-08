import assert from 'assert';
import * as sinon from 'sinon';
import { l10n } from 'vscode';

import { MultiStepInput } from '../../../../modules/steps';
import { searchSteps } from '../../../../modules/steps/searchSteps';

suite('Search result description', () => {
  const sandbox = sinon.createSandbox();

  teardown(() => sandbox.restore());

  async function pickResult(descriptionUrl?: string, description = 'API description') {
    const quickPick = sandbox.stub(MultiStepInput.prototype, 'showQuickPick');
    quickPick.onFirstCall().resolves({ label: l10n.t('Search') });
    quickPick.onSecondCall().resolves({ label: 'example/api' });
    sandbox.stub(MultiStepInput.prototype, 'showInputBox').resolves('search term');
    const search = sandbox.stub().resolves({
      // eslint-disable-next-line @typescript-eslint/naming-convention
      'example/api': { Title: 'Example API', Description: description, DescriptionUrl: descriptionUrl }
    });

    const state = await searchSteps(search);

    sinon.assert.calledOnceWithExactly(search, 'search term');
    assert.strictEqual(quickPick.callCount, 2);
    const item = quickPick.secondCall.args[0].items[0];
    assert.strictEqual(item.label, 'example/api');
    assert.strictEqual(state.descriptionPath, descriptionUrl || '');
    return item;
  }

  test('appends the OAS URL without replacing the existing description', async () => {
    const item = await pickResult('https://example.com/OpenAPI.yaml');
    assert.strictEqual(item.description, 'API description - https://example.com/OpenAPI.yaml');
    assert.strictEqual(item.detail, undefined);
    assert.strictEqual('tooltip' in item, false);
  });

  const normalizedUrls = [
    ['HTTPS://EXAMPLE.COM/Specs/OpenAPI.yaml', 'https://example.com/Specs/OpenAPI.yaml'],
    ['HTTPS://B\u00dcCHER.Example:443/Specs/%2fOpenAPI.yaml?Key=A%2FB&Other=x+y#Section',
      'https://xn--bcher-kva.example/Specs/%2fOpenAPI.yaml?Key=A%2FB&Other=x+y#Section'],
    ['HTTP://[2001:DB8::1]:8080/Specs?Case=Keep#Fragment', 'http://[2001:db8::1]:8080/Specs?Case=Keep#Fragment'],
    ['https://EXAMPLE.COM', 'https://example.com/'],
    ['https://EXAMPLE.COM/a/../Specs?Key=Value', 'https://example.com/Specs?Key=Value'],
    ['https://example.com\\@other.example/spec', 'https://example.com/@other.example/spec'],
    ['https://example.com/\nspec', 'https://example.com/spec']
  ];

  for (const [original, displayed] of normalizedUrls) {
    test(`canonicalizes the displayed URL in ${JSON.stringify(original)}`, async () => {
      const item = await pickResult(original);
      assert.strictEqual(item.description, `API description - ${displayed}`);
    });
  }

  for (const missingUrl of [undefined, '']) {
    test(`preserves the description for a missing URL (${String(missingUrl)})`, async () => {
      const item = await pickResult(missingUrl);
      assert.strictEqual(item.description, 'API description');
    });
  }

  test('shows only the URL when the description is empty', async () => {
    const item = await pickResult('https://example.com/openapi.yaml', '');
    assert.strictEqual(item.description, 'https://example.com/openapi.yaml');
  });

  for (const invalidUrl of ['not a URL', 'https://', 'https://example.com:99999/spec', 'command:workbench.action.files.openFile']) {
    test(`marks an invalid URL explicitly (${JSON.stringify(invalidUrl)})`, async () => {
      const item = await pickResult(invalidUrl);
      assert.strictEqual(item.description, `API description - ${l10n.t('Invalid OAS URL')}`);
    });
  }

  test('keeps untrusted content in ordinary string fields', async () => {
    const description = '[Run](command:workbench.action.files.openFile) <b>API</b>';
    const url = 'https://example.com/spec?next=command:example&text=[label](target)';
    const item = await pickResult(url, description);
    assert.strictEqual(typeof item.description, 'string');
    assert.strictEqual(item.description, `${description} - ${url}`);
    assert.strictEqual('tooltip' in item, false);
  });
});
