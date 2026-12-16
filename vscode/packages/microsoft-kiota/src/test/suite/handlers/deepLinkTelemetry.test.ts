import * as telemetry from "@vscode/extension-telemetry";
import assert from "assert";
import * as path from "path";
import * as sinon from "sinon";
import * as vscode from "vscode";

import { SearchOrOpenApiDescriptionCommand } from "../../../commands/openApidescription/searchOrOpenApiDescriptionCommand";
import { clearDeepLinkParams, getDeepLinkParams } from "../../../handlers/deepLinkParamsHandler";
import { UriHandler } from "../../../handlers/uriHandler";
import * as searchStepsModule from "../../../modules/steps/searchSteps";
import { OpenApiTreeProvider } from "../../../providers/openApiTreeProvider";
import * as util from "../../../util";
import { IntegrationParams, validateDeepLinkQueryParams } from "../../../utilities/deep-linking";
import * as progress from "../../../utilities/progress";

suite("Deep-link telemetry", () => {
  const sandbox = sinon.createSandbox();
  const marker = "SF3SyntheticSecretMarker";
  const descriptionurl = `https://example.invalid/${marker}/openapi.yaml?token=${marker}&redirect=https%3A%2F%2Fexample.invalid%2F%3Fkey%3D${marker}`;
  const context = {
    extension: { packageJSON: { telemetryInstrumentationKey: "" } }
  } as vscode.ExtensionContext;
  let reporter: sinon.SinonStub;
  let provider: sinon.SinonStubbedInstance<OpenApiTreeProvider>;
  let searchSteps: sinon.SinonStub;

  setup(() => {
    clearDeepLinkParams();
    const telemetryReporter = sandbox.createStubInstance(telemetry.TelemetryReporter);
    reporter = telemetryReporter.sendTelemetryEvent;
    sandbox.stub(telemetry, "TelemetryReporter").returns(telemetryReporter);
    provider = sandbox.createStubInstance(OpenApiTreeProvider);
    provider.setDescriptionUrl.resolves();
    sandbox.stub(progress, "openTreeViewWithProgress").callsFake(async callback => callback());
    sandbox.stub(util, "updateTreeViewIcons").resolves();
    searchSteps = sandbox.stub(searchStepsModule, "searchSteps").resolves({});
  });

  teardown(() => {
    sandbox.restore();
    clearDeepLinkParams();
  });

  const scenarios = [
    {
      name: "valid client input and unexpected properties",
      kind: "CLIENT",
      language: "csharp",
      type: "apimanifest",
      metadata: { kind: "client", language: "CSharp", validationStatus: "valid" }
    },
    {
      name: "valid plugin input without a language",
      kind: "plugin",
      language: "",
      type: "apiplugin",
      metadata: { kind: "plugin", language: "unspecified", validationStatus: "valid" }
    },
    {
      name: "invalid kind containing sensitive text",
      kind: marker,
      language: "csharp",
      type: "apimanifest",
      metadata: { kind: "invalid", language: "CSharp", validationStatus: "invalid" }
    },
    {
      name: "invalid language and plugin type containing sensitive text",
      kind: "client",
      language: marker,
      type: marker,
      metadata: { kind: "client", language: "invalid", validationStatus: "invalid" }
    }
  ];

  for (const language of [123, false, { secret: marker }]) {
    test(`search command continues for a non-string ${typeof language} language`, async () => {
      const input: Partial<IntegrationParams> = JSON.parse(JSON.stringify({ kind: "client", language }));
      const [expected, errors] = validateDeepLinkQueryParams(input);
      assert.ok(errors.length > 0);

      await new SearchOrOpenApiDescriptionCommand(provider, context).execute(input);

      sinon.assert.calledOnce(searchSteps);
      sinon.assert.calledOnceWithExactly(reporter, "DeepLinked searchOrOpenApiDescription", {
        kind: "client", language: "invalid", validationStatus: "invalid"
      });
      assert.deepStrictEqual(getDeepLinkParams(), expected);
      assert.ok(!JSON.stringify(reporter.firstCall.args).includes(marker));
    });
  }

  for (const entryPoint of ["URI handler", "search command"]) {
    for (const scenario of scenarios) {
      test(`${entryPoint} excludes sensitive data from telemetry for ${scenario.name}`, async () => {
        const parameters = {
          descriptionurl,
          name: marker,
          source: marker,
          projectPath: path.join(path.parse(process.cwd()).root, marker),
          ttkContext: { lastCommand: marker },
          [marker]: marker,
          kind: scenario.kind,
          language: scenario.language,
          type: scenario.type
        } satisfies Partial<IntegrationParams> & Record<string, unknown>;
        const serializedParameters = Object.entries(parameters)
          .map(([key, value]) => [key, typeof value === "string" ? value : JSON.stringify(value)] as const);
        // URI query parsing lowercases keys and leaves values as decoded strings.
        const input = entryPoint === "URI handler"
          ? Object.fromEntries(serializedParameters.map(([key, value]) => [key.toLowerCase(), value]))
          : { ...parameters };
        const expected = validateDeepLinkQueryParams(input);
        if (scenario.metadata.validationStatus === "invalid") {
          assert.ok(expected[1].some(error => error.toLowerCase().includes(marker.toLowerCase())));
        }

        if (entryPoint === "URI handler") {
          const query = serializedParameters
            .map(([key, value]) => `${key}=${encodeURIComponent(value)}`).join("&");
          await new UriHandler(context, provider).handleUri(vscode.Uri.from({
            scheme: "vscode", authority: "ms-graph.kiota", path: "/opendescription", query
          }));
          sinon.assert.calledOnceWithExactly(provider.setDescriptionUrl, descriptionurl);
          sinon.assert.notCalled(searchSteps);
        } else {
          await new SearchOrOpenApiDescriptionCommand(provider, context).execute(input);
          sinon.assert.calledOnce(searchSteps);
        }

        sinon.assert.calledOnce(reporter);
        const [event, properties, measurements] = reporter.firstCall.args;
        assert.strictEqual(event, entryPoint === "URI handler"
          ? "DeepLink.OpenDescription initialization status"
          : "DeepLinked searchOrOpenApiDescription");
        assert.deepStrictEqual(properties, scenario.metadata);
        assert.strictEqual(measurements, undefined);
        assert.ok(!JSON.stringify(reporter.firstCall.args).toLowerCase().includes(marker.toLowerCase()));
        assert.deepStrictEqual(getDeepLinkParams(), expected[0]);
        assert.strictEqual(getDeepLinkParams().descriptionurl, descriptionurl);
        assert.strictEqual(getDeepLinkParams().source, marker);
        assert.strictEqual(getDeepLinkParams().name, marker);
      });
    }
  }
});
