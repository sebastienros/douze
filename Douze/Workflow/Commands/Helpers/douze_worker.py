"""douze_worker.py: helper for Douze worker steps (protocol 2). Print it with `douze worker-helper python > douze_worker.py`.

    from douze_worker import serve

    def handle(file, ctx):
        return {"content": file.content.upper()}

    serve(handle, concurrency=4, name="my-worker")

The handler receives the file (path, content_type, metadata, and content: a str for text, bytes otherwise, None with
`content: false`) and ctx:
  - step, site, source, and options (the step's `with`),
  - log(message, level="info"): shows a message,
  - warn(message, file=None, line=None, column=None): shows a warning, and shows it again when the result comes from the
    cache,
  - error(message, file=None, line=None, column=None): fails the file once the handler returns; can be called several
    times.
It returns:
  - None: the file is dropped,
  - a str or bytes: the new content,
  - the file, or a dict with "content", "path", "content_type" and "metadata", all optional: what is omitted keeps the
    input's value, and the metadata is merged over the input's,
  - a list of those: several files.
An exception fails this file only; its `file`, `line` and `column` attributes give Douze a position.

With `group-by` (`group-by: all` for every file at once), use serve_groups: its handler receives the group (key, files)
and returns a list of files. A file with the path of one of the group is that file, changed; any other one is new.

With a concurrency above 1, handlers run in threads. Python 3.9 or later, no dependency.
"""
import base64
import json
import sys
import threading
import traceback
from concurrent.futures import ThreadPoolExecutor
from types import SimpleNamespace


def serve(handler, concurrency=1, name="worker"):
    _run("file", lambda request, ctx: handler(request.files[0], ctx), concurrency, name)


def serve_groups(handler, concurrency=1, name="worker"):
    _run("group", lambda request, ctx: handler(SimpleNamespace(key=request.key, files=request.files), ctx), concurrency, name)


class _Log:
    """stdout is the protocol's: what a library prints is a message."""

    def __init__(self, log):
        self._log = log
        self._buffer = ""

    def write(self, text):
        self._buffer += text
        *lines, self._buffer = self._buffer.split("\n")
        for line in lines:
            if line:
                self._log(line)
        return len(text)

    def flush(self):
        pass


def _run(kind, handler, concurrency, name):
    stdin, stdout, lock = sys.stdin.buffer, sys.stdout.buffer, threading.Lock()

    def out(message):
        line = json.dumps(message, ensure_ascii=False, separators=(",", ":"), default=str).encode("utf-8", "surrogatepass") + b"\n"
        with lock:
            stdout.write(line)
            stdout.flush()

    def log(message, level="info"):
        out({"type": "log", "level": level, "message": str(message)})

    sys.stdout = _Log(log)
    shared, groups = {}, {}

    def handle(request):
        file = request.files[0].path if kind == "file" and request.files else None
        errors = []

        def warn(message, file=file, line=None, column=None):
            out({"type": "log", "id": request.id, "level": "warn", "message": str(message), "file": file, "line": line, "column": column})

        def error(message, file=file, line=None, column=None):
            errors.append({"message": str(message), "file": file, "line": line, "column": column})

        try:
            if kind != ("file" if request.key is None else "group"):
                raise RuntimeError("the step has 'group-by': use serve_groups" if kind == "file" else "the step has no 'group-by': use serve")

            contents = {x.path: x.content for x in request.files}
            result = handler(request, SimpleNamespace(**shared, log=log, warn=warn, error=error))

            if not errors:
                results = [] if result is None else list(result) if isinstance(result, (list, tuple)) else [result]
                results = [_encode(x, contents, file) for x in results]

                # A message per file, so that no line holds a whole site.
                if len(results) > 1:
                    for item in results:
                        out({"type": "output", "id": request.id, "files": [item]})
                    results = []

                out({"type": "result", "id": request.id, "files": results})
                return
        except Exception as e:
            log(f"{file or request.key}: {traceback.format_exc()}", "debug")
            error(str(e) or type(e).__name__, getattr(e, "file", None) or file, getattr(e, "line", None), getattr(e, "column", None))

        out({"type": "error", "id": request.id, "errors": errors})

    with ThreadPoolExecutor(max_workers=max(1, concurrency)) as pool:
        start = (lambda request: pool.submit(handle, request)) if concurrency > 1 else handle

        for line in stdin:
            message = json.loads(line)
            type_ = message.get("type")

            if type_ == "hello":
                shared = {"step": message["step"], "options": message.get("options") or {}, "site": message.get("site"), "source": message.get("source")}
                out({"type": "ready", "protocol": 2, "concurrency": concurrency, "name": name})
            elif type_ == "group":
                # Its files follow, a message each.
                group = SimpleNamespace(id=message["id"], key=message["key"], count=message["count"], files=[])
                if group.count == 0:
                    start(group)
                else:
                    groups[group.id] = group
            elif type_ == "file":
                group = groups.get(message["id"])
                if group is None:
                    start(SimpleNamespace(id=message["id"], key=None, files=[_decode(message)]))
                else:
                    group.files.append(_decode(message))
                    if len(group.files) == group.count:
                        start(groups.pop(group.id))
            elif type_ == "shutdown":
                break


def _decode(message):
    content = message.get("content")
    if message.get("encoding") == "base64":
        content = base64.b64decode(content)
    return SimpleNamespace(path=message["path"], content_type=message.get("contentType"), metadata=message.get("metadata") or {}, content=content)


def _encode(result, contents, default_path):
    if isinstance(result, (str, bytes, bytearray)):
        result = {"content": result}
    elif isinstance(result, SimpleNamespace):
        result = vars(result)

    path, content = result.get("path"), result.get("content")
    file = {"path": path, "contentType": result.get("content_type"), "metadata": result.get("metadata")}

    if isinstance(content, str):
        # A text that did not change stays in Douze.
        if content != contents.get(path or default_path):
            file.update(encoding="utf8", content=content)
    elif isinstance(content, (bytes, bytearray)):
        file.update(encoding="base64", content=base64.b64encode(content).decode("ascii"))
    elif content is not None:
        raise TypeError("content must be a str or bytes")

    return file
