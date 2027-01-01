// .NET lives here, beside the page. One message in, one message out.
import { dotnet } from './_framework/dotnet.js';

const runtime = await dotnet.create();
const { Program } = await runtime.getAssemblyExports(runtime.getConfig().mainAssemblyName);
self.onmessage = ({ data: { id, file, request } }) => {
  try {
    if (file) return self.postMessage({ id, answer: JSON.parse(Program.Open(new Uint8Array(file))) });
    const answer = JSON.parse(Program.Make(request.output, request.side, request.quality, request.document, request.smart));
    const bytes = answer.refused ? null : Program.Result();
    self.postMessage({ id, answer, bytes }, bytes ? [bytes.buffer] : []);
  } catch (error) {
    self.postMessage({ id, error: String(error) });
  }
};
self.postMessage({ ready: true, maxBytes: Program.MaxBytes() });
