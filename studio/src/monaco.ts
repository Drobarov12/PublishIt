// Monaco bundled with the app (not from a CDN): Studio's CSP only allows its own origin, and self-hosted setups
// may have no internet. Only the editor core and the PostgreSQL language are included.
import * as monaco from "monaco-editor/editor/editor.api";
import "monaco-editor/languages/definitions/pgsql/register";
import EditorWorker from "monaco-editor/editor/editor.worker?worker";
import { loader } from "@monaco-editor/react";

self.MonacoEnvironment = { getWorker: () => new EditorWorker() };
loader.config({ monaco });
