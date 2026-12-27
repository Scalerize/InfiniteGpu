"""Host limits for one trusted, short-lived, offline Python invocation.

An audit hook is defense in depth. Native Python extensions can bypass it. The
host must never approve Internet-supplied Python or use this as a multitenant
sandbox. Only data-only ONNX packages leave the capture environment.
"""

from __future__ import annotations

import contextlib
import os
import signal
import subprocess
import sys
from pathlib import Path

from .contract import BridgeError, MediaProcessor, Limits, MIB, Request, require


def environment(scratch: Path) -> dict[str, str]:
    system = {k: os.environ[k] for k in ("SystemRoot", "WINDIR", "LANG", "LC_ALL") if k in os.environ}
    if os.name == "nt":
        system["PATH"] = os.pathsep.join((str(Path(sys.executable).parent), sys.base_prefix,
                                          os.path.join(system["SystemRoot"], "System32")))
        # Avoid starting the venv redirector as a second Windows process. Using
        # the same launcher variable as venv keeps site-packages isolated.
        system["__PYVENV_LAUNCHER__"] = sys.executable
    else:
        system["PATH"] = os.path.dirname(sys.executable) + os.pathsep + os.defpath
    paths = ("TEMP", "TMP", "TMPDIR", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA",
             "XDG_CACHE_HOME", "TORCH_HOME", "HF_HOME", "TORCHINDUCTOR_CACHE_DIR")
    return system | dict.fromkeys(paths, str(scratch)) | {
        "USER": "bridge", "USERNAME": "bridge",
        "HF_HUB_OFFLINE": "1", "HF_HUB_DISABLE_TELEMETRY": "1", "HF_HUB_DISABLE_IMPLICIT_TOKEN": "1",
        "TRANSFORMERS_OFFLINE": "1", "DIFFUSERS_OFFLINE": "1", "CUDA_VISIBLE_DEVICES": "",
        "OMP_NUM_THREADS": "1", "MKL_NUM_THREADS": "1", "OPENBLAS_NUM_THREADS": "1",
        "TOKENIZERS_PARALLELISM": "false", "TORCH_DEVICE_BACKEND_AUTOLOAD": "0",
    }


@contextlib.contextmanager
def _windows_job(pid: int, memory_bytes: int):
    import ctypes as c
    from ctypes import wintypes as w

    class Basic(c.Structure):
        _fields_ = [
            ("process_time", c.c_int64), ("job_time", c.c_int64), ("flags", w.DWORD),
            ("min_ws", c.c_size_t), ("max_ws", c.c_size_t), ("active", w.DWORD),
            ("affinity", c.c_size_t), ("priority", w.DWORD), ("scheduling", w.DWORD),
        ]

    class Extended(c.Structure):
        _fields_ = [
            ("basic", Basic), ("io", c.c_uint64 * 6), ("process_bytes", c.c_size_t),
            ("job_bytes", c.c_size_t), ("peak_process", c.c_size_t), ("peak_job", c.c_size_t),
        ]

    api = c.WinDLL("kernel32", use_last_error=True)
    for symbol, args, result in (
        ("CreateJobObjectW", [w.LPVOID, w.LPCWSTR], w.HANDLE),
        ("OpenProcess", [w.DWORD, w.BOOL, w.DWORD], w.HANDLE),
        ("SetInformationJobObject", [w.HANDLE, c.c_int, w.LPVOID, w.DWORD], w.BOOL),
        ("AssignProcessToJobObject", [w.HANDLE, w.HANDLE], w.BOOL),
        ("CloseHandle", [w.HANDLE], w.BOOL),
    ):
        func = getattr(api, symbol)
        func.argtypes = args
        func.restype = result
    job = api.CreateJobObjectW(None, None)
    require(job, "isolation_failed")
    try:
        # JOB_OBJECT_LIMIT_ACTIVE_PROCESS, PROCESS_MEMORY, KILL_ON_JOB_CLOSE
        info = Extended()
        info.basic.flags = 0x8 | 0x100 | 0x2000
        info.basic.active = 1
        info.process_bytes = memory_bytes
        require(api.SetInformationJobObject(job, 9, c.byref(info), c.sizeof(info)), "isolation_failed")
        handle = api.OpenProcess(0x100 | 0x1, False, pid)  # SET_QUOTA | TERMINATE
        require(handle, "isolation_failed")
        try:
            require(api.AssignProcessToJobObject(job, handle), "isolation_failed")
        finally:
            api.CloseHandle(handle)
        yield
    finally:
        api.CloseHandle(job)


def supervise(script: Path, scratch: Path, instruction: bytes, limits: Limits) -> int:
    executable = getattr(sys, "_base_executable", sys.executable) if os.name == "nt" else sys.executable
    with subprocess.Popen(
        [executable, "-I", "-B", str(script)], cwd=scratch, env=environment(scratch),
        stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        start_new_session=(os.name != "nt"), creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    ) as process:
        try:
            job = (_windows_job(process.pid, limits.memory_mib * MIB)
                   if os.name == "nt" else contextlib.nullcontext())
            with job:
                # The child blocks on stdin until hard limits are active.
                try:
                    process.communicate(instruction, timeout=limits.timeout)
                except subprocess.TimeoutExpired as error:
                    # Terminate before dropping the Windows job handle. A second
                    # TerminateProcess during job teardown can race with the OS.
                    if os.name == "nt":
                        process.kill()
                        process.wait()
                    raise BridgeError("timeout") from error
                return process.returncode
        finally:
            if process.poll() is None:
                if os.name == "nt":
                    with contextlib.suppress(PermissionError):
                        process.kill()
                else:
                    with contextlib.suppress(ProcessLookupError):
                        os.killpg(process.pid, signal.SIGKILL)
                process.wait()


def host_limits(limits: Limits) -> None:
    if os.name != "nt":
        try:
            import resource
            for kind, maximum in (
                (resource.RLIMIT_AS, limits.memory_mib * MIB),
                (resource.RLIMIT_CPU, limits.timeout + 1),
                (resource.RLIMIT_FSIZE, limits.output_mib * MIB),
                (resource.RLIMIT_CORE, 0),
            ):
                old = resource.getrlimit(kind)[1]
                if old != resource.RLIM_INFINITY:
                    maximum = min(maximum, old)
                resource.setrlimit(kind, (maximum, maximum))
        except (OSError, ImportError, ValueError) as error:
            raise BridgeError("isolation_failed") from error


def restrict(request: Request, scratch: Path, result: Path) -> None:
    """Constrain ordinary Python file access and prohibit network and new processes."""
    read_roots = ()
    if request.source.kind != "module":
        read_roots += (request.source.path,)
        read_roots += tuple(a.path for a in request.source.adapters)
        if request.source.processor:
            read_roots += (request.source.processor.path,)
    read_files = {t.file for t in request.inputs if t.file}
    if request.source.kind == "module":
        read_files.update(request.source.path.parent / h.file for h in request.source.external)
    if request.source.weights:
        read_files.add(request.source.weights)
    if request.training and request.training.frozen and request.training.frozen.state:
        read_files.update((request.training.frozen.receipt, request.training.frozen.state))
    if isinstance(request.source.processor, MediaProcessor):
        read_files.add(request.source.processor.file)
    restrict_paths((scratch, result), read_roots, read_files)


def restrict_paths(write_roots: tuple[Path, ...], sources: tuple[Path, ...], read_files: set[Path]) -> None:
    read_roots = (*write_roots, *sources, Path(sys.prefix).resolve(), Path(sys.base_prefix).resolve(),
                  Path(__file__).resolve().parents[1])
    # A small set of non-sensitive platform queries is needed by standard
    # library and CPU backends on Linux.
    if os.name != "nt":
        read_files.update(map(Path, ("/proc/cpuinfo", "/proc/meminfo", "/etc/os-release",
                                     "/usr/lib/os-release", "/proc/self/stat", "/proc/self/maps")))
    blocked = {"socket.connect", "socket.bind", "socket.getaddrinfo", "socket.gethostbyname",
               "socket.sendto", "socket.sendmsg", "subprocess.Popen", "os.system", "os.exec",
               "os.posix_spawn", "os.spawn", "os.fork", "os.forkpty", "os.startfile",
               "os.symlink", "os.link", "os.chdir", "os.truncate", "os.chown", "os.chmod"}
    write_ops = {"os.mkdir", "os.rmdir", "os.remove", "os.rename", "os.utime"}
    flags = os.O_WRONLY | os.O_RDWR | os.O_CREAT | os.O_TRUNC | os.O_APPEND

    def allowed(value, writing: bool) -> bool:
        if isinstance(value, int):
            return True
        value = os.fsdecode(value)
        if value == os.devnull:
            return True
        if value.startswith(("\\\\", "//")):
            return False
        path = Path(value).resolve()
        if not writing and path in read_files:
            return True
        return any(path.is_relative_to(root) for root in (write_roots if writing else read_roots))

    def guard(event, args):
        if event in blocked:
            raise PermissionError("forbidden_operation")
        if event == "open" and not allowed(args[0], bool(args[2] & flags)):
            raise PermissionError("forbidden_operation")
        if event in write_ops and (
            not allowed(args[0], True) or event == "os.rename" and not allowed(args[1], True)
        ):
            raise PermissionError("forbidden_operation")

    sys.addaudithook(guard)
