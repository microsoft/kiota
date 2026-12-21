// You can import and use all API from the 'vscode' module
// as well as import your extension to test it
import { KiotaGenerationLanguage, KiotaLogEntry } from "@microsoft/kiota";
import * as telemetryModule from "@vscode/extension-telemetry";
import assert from "assert";
import * as path from "path";
import * as sinon from "sinon";
import * as vscode from 'vscode';

import * as generateModule from "../../../commands/generate/generateClientCommand";
import * as generationUtil from "../../../commands/generate/generation-util";
import * as deepLinkParamsHandler from "../../../handlers/deepLinkParamsHandler";
import * as generateStepsModule from "../../../modules/steps/generateSteps";
import * as dependenciesModule from "../../../providers/dependenciesViewProvider";
import * as treeModule from "../../../providers/openApiTreeProvider";
import * as settingsModule from "../../../types/extensionSettings";
import { WorkspaceGenerationContext } from "../../../types/WorkspaceGenerationContext";
import * as deepLinking from "../../../utilities/deep-linking";
import { IntegrationParams, transformToGenerationConfig } from "../../../utilities/deep-linking";
import * as msgUtilitiesModule from "../../../utilities/messaging";

let context: vscode.ExtensionContext = {
    subscriptions: [],
    workspaceState: {
        update: sinon.stub().resolves(),
        keys: sinon.stub().returns([]),
        get: sinon.stub().returns(undefined)
    } as vscode.Memento,
    globalState: {} as any,
    secrets: {} as vscode.SecretStorage,
    extensionUri: vscode.Uri.parse(''),
    extensionPath: '',
    environmentVariableCollection: {} as vscode.GlobalEnvironmentVariableCollection,
    storagePath: '',
    globalStoragePath: '',
    logPath: '',
    languageModelAccessInformation: {} as any,
    extensionMode: vscode.ExtensionMode.Test,
    asAbsolutePath: (relativePath: string) => relativePath,
    storageUri: vscode.Uri.parse(''),
    globalStorageUri: vscode.Uri.parse(''),
    logUri: vscode.Uri.parse(''),
    extension: {
        packageJSON: {
            telemetryInstrumentationKey: ""
        }
    } as vscode.Extension<any>
};

let extensionSettings = {
    includeAdditionalData: false,
    backingStore: false,
    excludeBackwardCompatible: false,
    cleanOutput: false,
    clearCache: true,
    disableValidationRules: [],
    structuredMimeTypes: [],
    languagesSerializationConfiguration: {
        [KiotaGenerationLanguage.CSharp]: { serializers: [], deserializers: [] },
        [KiotaGenerationLanguage.Go]: { serializers: [], deserializers: [] },
        [KiotaGenerationLanguage.Java]: { serializers: [], deserializers: [] },
        [KiotaGenerationLanguage.PHP]: { serializers: [], deserializers: [] },
        [KiotaGenerationLanguage.Python]: { serializers: [], deserializers: [] },
        [KiotaGenerationLanguage.Ruby]: { serializers: [], deserializers: [] },
        [KiotaGenerationLanguage.TypeScript]: { serializers: [], deserializers: [] },
        [KiotaGenerationLanguage.Dart]: { serializers: [], deserializers: [] },
        [KiotaGenerationLanguage.HTTP]: { serializers: [], deserializers: [] },
    },
};

let result: KiotaLogEntry[] = [{ level: 1, message: "Parsing OpenAPI file" }, { level: 2, message: "Generation completed successfully" }];

const setWorkspaceGenerationContext = (params: Partial<WorkspaceGenerationContext>): void => { };

suite('GenerateClientCommand Test Suite', () => {
    const sanbox = sinon.createSandbox();
    let myOutputChannel = vscode.window.createOutputChannel("Kiota", {
        log: true,
    });
    teardown(() => {
        sanbox.restore();
    });

    test('test function getName of GenerateClientCommand', () => {
        var treeProvider = sinon.createStubInstance(treeModule.OpenApiTreeProvider);
        var viewProvider = sinon.createStubInstance(dependenciesModule.DependenciesViewProvider);
        const generateClientCommand = new generateModule.GenerateClientCommand(treeProvider, context, viewProvider, setWorkspaceGenerationContext, myOutputChannel);
        assert.strictEqual("kiota.openApiExplorer.generateClient", generateClientCommand.getName());
    });

    test('test function execute of GenerateClientCommand with 0 selected paths', async () => {
        var treeProvider = sinon.createStubInstance(treeModule.OpenApiTreeProvider);
        treeProvider.getSelectedPaths.returns([]);
        var viewProvider = sinon.createStubInstance(dependenciesModule.DependenciesViewProvider);
        const vscodeWindowSpy = sinon.stub(vscode.window, "showErrorMessage");
        const generateClientCommand = new generateModule.GenerateClientCommand(treeProvider, context, viewProvider, setWorkspaceGenerationContext, myOutputChannel);
        await generateClientCommand.execute();
        assert.strictEqual((treeProvider.getSelectedPaths()).length, 0);
        sinon.assert.calledOnceWithMatch(vscodeWindowSpy, vscode.l10n.t("No endpoints selected, select endpoints first"));
        vscodeWindowSpy.restore();
    });

    test.skip('test function execute of GenerateClientCommand with descriptionUrl unset', async () => {
        var treeProvider = sinon.createStubInstance(treeModule.OpenApiTreeProvider);
        treeProvider.getSelectedPaths.returns(["repairs"]);
        treeProvider.apiTitle = "Repairs OAD";
        var viewProvider = sinon.createStubInstance(dependenciesModule.DependenciesViewProvider);
        const vscodeWindowSpy = sinon.mock(vscode.window).expects(
            "showErrorMessage").once().withArgs(
                vscode.l10n.t("No description found, select a description first")
            );
        let config: Partial<generateStepsModule.GenerateState> = { generationType: "client" };
        const generateStepsFn = sinon.stub(generateStepsModule, "generateSteps");
        generateStepsFn.resolves(config);
        const showUpgradeWarningMessageStub = sinon.stub(msgUtilitiesModule, "showUpgradeWarningMessage");
        const generateClientCommand = new generateModule.GenerateClientCommand(treeProvider, context, viewProvider, setWorkspaceGenerationContext, myOutputChannel);
        await generateClientCommand.execute();
        assert.strictEqual((treeProvider.getSelectedPaths()).length, 1);
        vscodeWindowSpy.verify();
        let stateInfo: Partial<generateStepsModule.GenerateState> = {
            clientClassName: treeProvider.clientClassName,
            clientNamespaceName: treeProvider.clientNamespaceName,
            language: treeProvider.language,
            outputPath: treeProvider.outputPath,
            pluginName: "RepairsOAD"
        };
        assert.strictEqual(!treeProvider.descriptionUrl, true);
        sinon.assert.calledOnceWithMatch(generateStepsFn, stateInfo, undefined, {});
        sinon.assert.calledOnce(showUpgradeWarningMessageStub);
        sinon.restore();
    });

    test.skip('test successful completion of function execute of GenerateClientCommand', async () => {
        var treeProvider = sinon.createStubInstance(treeModule.OpenApiTreeProvider);
        sinon.stub(
            treeProvider, "descriptionUrl"
        ).get(
            function getterFn() {
                return "https://graph.microsoft.com/v1.0/$metadata";
            }
        );
        treeProvider.getSelectedPaths.returns(["repairs"]);
        treeProvider.apiTitle = "Repairs OAD";
        var viewProvider = sinon.createStubInstance(dependenciesModule.DependenciesViewProvider);
        const showUpgradeWarningMessageStub = sinon.stub(msgUtilitiesModule, "showUpgradeWarningMessage");
        const getExtensionSettingsStub = sinon.stub(settingsModule, "getExtensionSettings").onFirstCall().returns(extensionSettings);
        //set deeplinkparams with name provided.
        var pluginParams: any = {
            name: "OverridingRepairsOADname", //sanitized before setDeepLinkParams is called
            kind: "plugin",
            type: "ApiPlugin",
            source: "tafutaAPI"
        };
        let config: Partial<generateStepsModule.GenerateState> = { generationType: "plugin", outputPath: "path/to/temp/folder", pluginName: pluginParams.name };
        const generateStepsFn = sinon.stub(generateStepsModule, "generateSteps");
        generateStepsFn.resolves(config);
        deepLinkParamsHandler.setDeepLinkParams(pluginParams);

        //stub and call generateCommand
        const generateClientCommand = new generateModule.GenerateClientCommand(treeProvider, context, viewProvider, setWorkspaceGenerationContext, myOutputChannel);
        const generatePluginAndRefreshUIExpectation = sinon.mock(generateClientCommand).expects(
            "generatePluginAndRefreshUI").once().withArgs(
                config, extensionSettings, "path/to/temp/folder", ["repairs"]
            );
        generatePluginAndRefreshUIExpectation.resolves(result);
        await generateClientCommand.execute();
        assert.strictEqual((treeProvider.getSelectedPaths()).length, 1);
        assert.strictEqual(!treeProvider.descriptionUrl, false);
        let stateInfo = await transformToGenerationConfig(pluginParams);
        sinon.assert.calledOnceWithMatch(generateStepsFn, stateInfo, undefined, pluginParams);
        sinon.assert.calledOnce(showUpgradeWarningMessageStub);
        sinon.assert.calledOnceWithMatch(getExtensionSettingsStub, "kiota");

        // assert successful call to method generatePluginAndRefreshUI
        generatePluginAndRefreshUIExpectation.verify();
        sinon.restore();
    });

    suite('Teams Toolkit integration', () => {
        function setupToolkitGeneration(ttkContext?: IntegrationParams["ttkContext"]) {
            const treeProvider = sanbox.createStubInstance(treeModule.OpenApiTreeProvider);
            sanbox.stub(treeProvider, "descriptionUrl").get(() => "https://example.test/openapi.yml");
            treeProvider.getSelectedPaths.returns(["repairs"]);
            const viewProvider = sanbox.createStubInstance(dependenciesModule.DependenciesViewProvider);
            const pluginParams: Partial<IntegrationParams> = {
                name: "Repairs",
                kind: "plugin",
                type: "apimanifest",
                source: "TTK",
                ttkContext
            };
            const config: Partial<generateStepsModule.GenerateState> = {
                generationType: "apimanifest",
                outputPath: path.join("test", "output"),
                pluginName: "Repairs",
                pluginTypes: ["ApiManifest"]
            };
            const outputPath = path.join("test", "output", "appPackage");
            sanbox.stub(deepLinkParamsHandler, "getDeepLinkParams").returns(pluginParams);
            const clearDeepLinkParams = sanbox.stub(deepLinkParamsHandler, "clearDeepLinkParams");
            sanbox.stub(deepLinking, "transformToGenerationConfig").resolves(config);
            sanbox.stub(generationUtil, "getLanguageInformation").resolves(undefined);
            sanbox.stub(generateStepsModule, "generateSteps").resolves(config);
            sanbox.stub(settingsModule, "getExtensionSettings").returns(extensionSettings);
            sanbox.stub(msgUtilitiesModule, "showUpgradeWarningMessage").resolves();
            const updateState = sanbox.stub().resolves();
            const testContext = {
                ...context,
                workspaceState: { ...context.workspaceState, update: updateState }
            };
            const command = new generateModule.GenerateClientCommand(treeProvider, testContext, viewProvider, setWorkspaceGenerationContext, myOutputChannel);
            const generateManifest = sanbox.mock(command).expects("generateManifestAndRefreshUI")
                .once().withExactArgs(config, extensionSettings, outputPath, ["repairs"]);
            generateManifest.resolves({ isSuccess: true, logs: [] });
            const executeCommand = sanbox.stub(vscode.commands, "executeCommand").resolves();
            const reporter = sanbox.createStubInstance(telemetryModule.TelemetryReporter);
            sanbox.stub(telemetryModule, "TelemetryReporter").returns(reporter);
            const telemetry = reporter.sendTelemetryEvent;
            const showError = sanbox.stub(vscode.window, "showErrorMessage");
            return { command, treeProvider, config, outputPath, ttkContext, generateManifest, executeCommand, telemetry, showError, updateState, clearDeepLinkParams };
        }

        function assertCompletedGeneration(fixture: ReturnType<typeof setupToolkitGeneration>) {
            fixture.generateManifest.verify();
            sinon.assert.calledWithExactly(fixture.executeCommand, 'fx-extension.createprojectfromkiota', [
                path.join(fixture.outputPath, "repairs-openapi.yml"),
                path.join(fixture.outputPath, "repairs-apiplugin.json"),
                fixture.ttkContext
            ]);
            sinon.assert.calledOnceWithExactly(fixture.updateState, 'generatedOutput', {
                outputPath: fixture.outputPath,
                config: fixture.config,
                clientClassName: "Repairs"
            });
            sinon.assert.calledOnce(fixture.clearDeepLinkParams);
            sinon.assert.notCalled(fixture.showError);
        }

        test('preserves successful Toolkit invocation and UI cleanup', async () => {
            const fixture = setupToolkitGeneration({ lastCommand: 'createDeclarativeCopilotWithManifest' });
            await fixture.command.execute();
            assertCompletedGeneration(fixture);
            sinon.assert.calledOnce(fixture.treeProvider.closeDescription);
            sinon.assert.notCalled(fixture.telemetry);
        });

        const sensitiveDetails = {
            message: "Synthetic credential: test-only-token",
            name: "SyntheticPrivateError",
            stack: "C:\\synthetic-private\\input.yml",
            code: "synthetic-private-code",
            url: "https://example.test/private?token=test-only-token"
        };
        const toJSON = sinon.stub().returns(sensitiveDetails);
        const failureCases: { name: string; error: unknown }[] = [
            { name: "secret-bearing object", error: sensitiveDetails },
            { name: "custom error", error: Object.assign(new Error(sensitiveDetails.message), sensitiveDetails) },
            { name: "custom toJSON", error: { toJSON } },
            { name: "throwing toJSON", error: { toJSON: () => { throw new Error(sensitiveDetails.message); } } }
        ];
        for (const failure of failureCases) {
            test(`emits only a fixed category for a ${failure.name} and preserves failure flow`, async () => {
                const fixture = setupToolkitGeneration();
                fixture.executeCommand.withArgs('fx-extension.createprojectfromkiota').callsFake(async () => { throw failure.error; });
                await fixture.command.execute();
                assertCompletedGeneration(fixture);
                sinon.assert.calledOnceWithExactly(fixture.telemetry,
                    "DeepLinked fx-extension.createprojectfromkiota",
                    { error: "toolkit_project_creation_failed" }
                );
                sinon.assert.notCalled(fixture.treeProvider.closeDescription);
                sinon.assert.calledOnce(fixture.executeCommand);
                sinon.assert.notCalled(toJSON);
            });
        }
    });
});