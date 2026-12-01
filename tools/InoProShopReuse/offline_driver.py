# -*- coding: utf-8 -*-
"""InoProShop offline, single-shot engineering driver (Python 2.7 / IronPython 2.7).

Started by an explicitly configured InoProShop/CODESYS ScriptEngine instance as:

    InoProShop.exe --noUI --noConsole --profile=<exact> --runscript=<absolute driver>

It performs exactly one request and then exits:

  * request  : JSON file named by environment variable ``PLCMCP_INOPROSHOP_REQUEST``
  * result   : JSON file named by environment variable ``PLCMCP_INOPROSHOP_RESULT``
               (written atomically: tmp file + rename, UTF-8, no BOM)

No network, no device/online access, no arbitrary ``eval``/``exec`` of caller text,
no attach to an existing IDE session, no download/force/run-stop.

--------------------------------------------------------------------------
Provenance (behavioural reuse, not a verbatim copy)
--------------------------------------------------------------------------
Upstream: ``x2124824695-stack/inoproshop-mcp`` @
``78a8f0caaabd63c4a73e3820f7c9006bffb61b8b`` (MIT, see LICENSE / NOTICE.md).

  src/scripts/_text_utils.py             -> to_text(), _json_default(), UTF-8 emit
  src/scripts/find_object_by_path.py     -> resolve_object() traversal, made stricter
                                            (exact segment match, ambiguity is an
                                            error instead of first-match guessing)
  src/scripts/set_pou_code.py            -> op_set_pou_code(): hash gate, readback,
                                            save, rollback (expectedHash mandatory)
  src/scripts/compile_project.py         -> op_compile(): dynamic message-category
                                            discovery, hardcoded fallback GUIDs,
                                            clear-before-build, severity decoding,
                                            fail-closed diagnostics collection
  src/scripts/get_compile_messages.py    -> diagnostic field extraction fallbacks
  src/scripts/create_project_archive.py  -> op_export(): save_archive probing and
                                            post-write existence/size check
  src/scripts/_source_reader.py          -> hash + coverage vocabulary
                                            (sourceScope / coverage.complete)
  src/ipc.ts                             -> atomic write (tmp + fsync + rename)

Deliberately NOT imported from upstream: online/device tools, session attach,
watcher/stdio bridge, arbitrary script execution, download, run/stop, force,
and the LIMIT bundle (no licence for that bundle exists in this project).
"""

import hashlib
import json
import os
import sys
import traceback

REQUEST_ENV_VAR = 'PLCMCP_INOPROSHOP_REQUEST'
RESULT_ENV_VAR = 'PLCMCP_INOPROSHOP_RESULT'
IMPORT_ONLY_ENV_VAR = 'PLCMCP_INOPROSHOP_DRIVER_IMPORT_ONLY'

TEMP_SUFFIX = '.plcmcp-tmp'

OPERATION_INSPECT = 'inspect'
OPERATION_READ_POU = 'read_pou'
OPERATION_SET_POU_CODE = 'set_pou_code'
OPERATION_COMPILE = 'compile'
OPERATION_EXPORT = 'export'

SUPPORTED_OPERATIONS = (
    OPERATION_INSPECT,
    OPERATION_READ_POU,
    OPERATION_SET_POU_CODE,
    OPERATION_COMPILE,
    OPERATION_EXPORT,
)

# Compile message categories observed by upstream via
# script_engine.system.get_message_categories(). Used ONLY as a fallback when
# dynamic enumeration yields nothing; a build-category observation is still
# required afterwards, so the fallback cannot manufacture a success.
COMPILE_CATEGORY_GUIDS = (
    '97F48D64-A2A3-4856-B640-75C046E37EA9',  # Build
    '220493A1-F49B-4416-9A3F-A545DB707CBE',  # Additional code checks
    '217BC73E-759B-4A3C-BFA1-991C938A6541',  # Precompile
)
BUILD_CATEGORY_GUID = COMPILE_CATEGORY_GUIDS[0]

KEEP_SEVERITIES = ('fatal', 'error', 'warning')
FAILING_SEVERITIES = ('fatal', 'error')

EXPORT_SAVE_METHODS = ('save_archive', 'save_as_archive', 'archive', 'save_archived')
LIBRARY_POOL_METHODS = (
    'check_all_pool_objects',
    'checkall_pool_objects',
    'check_pool_objects',
    'compile_pool_objects',
    'build_all',
    'check_all',
)

REQUEST_FIELDS = ('operation', 'projectPath', 'arguments', 'requestId')
READ_ARGUMENTS = ('pouPath',)
SET_ARGUMENTS = ('pouPath', 'expectedHash', 'declaration', 'implementation')
EXPORT_ARGUMENTS = ('outputPath', 'comment')
INSPECT_ARGUMENTS = ()

_HEX_DIGITS = '0123456789abcdef'

try:  # Python 2 / IronPython 2.7
    _TEXT_TYPE = unicode  # noqa: F821  (pylint: disable=undefined-variable)
except NameError:  # Python 3
    _TEXT_TYPE = str

_BINARY_TYPE = bytes


# ---------------------------------------------------------------------------
# Text and JSON helpers (from upstream src/scripts/_text_utils.py)
# ---------------------------------------------------------------------------

def to_text(value):
    """Coerce any byte/str/unicode/.NET string proxy to unicode, defensively.

    CODESYS textual fields can return cp1252 bytes; decoding them as UTF-8 only
    would raise and turn a readable project into a hard failure.
    """
    if value is None:
        return u''
    if isinstance(value, _TEXT_TYPE):
        return value
    if isinstance(value, _BINARY_TYPE):
        for encoding in ('utf-8', 'cp1252', 'latin-1'):
            try:
                return value.decode(encoding)
            except Exception:
                continue
        return value.decode('latin-1', 'replace')
    try:
        return _TEXT_TYPE(value)
    except Exception:
        try:
            return _TEXT_TYPE(str(value))
        except Exception:
            return u''


def encode_utf8(text):
    """Encode to UTF-8 bytes, tolerating an already-binary Python 2 ``str``."""
    if isinstance(text, _BINARY_TYPE) and not isinstance(text, _TEXT_TYPE):
        return text
    return to_text(text).encode('utf-8')


def _json_default(value):
    """json.dumps fallback for IronPython longs / .NET numeric proxies."""
    try:
        return int(value)
    except Exception:
        pass
    try:
        return to_text(value)
    except Exception:
        return None


def json_dumps(payload):
    """Serialise to a unicode JSON document without double UTF-8 encoding."""
    try:
        return to_text(json.dumps(payload, ensure_ascii=False, default=_json_default))
    except Exception:
        return to_text(json.dumps(payload, ensure_ascii=True, default=_json_default))


# ---------------------------------------------------------------------------
# Filesystem helpers
# ---------------------------------------------------------------------------

def normalize_path(path):
    return os.path.normcase(os.path.abspath(to_text(path)))


def read_json_file(path):
    handle = open(path, 'rb')
    try:
        raw = handle.read()
    finally:
        handle.close()
    return json.loads(to_text(raw))


def write_json_atomic(path, payload):
    """Atomic JSON write: tmp file, flush, optional fsync, then rename."""
    directory = os.path.dirname(os.path.abspath(path))
    if directory and not os.path.isdir(directory):
        raise IOError('result directory does not exist: %s' % directory)
    data = encode_utf8(json_dumps(payload))
    tmp_path = path + TEMP_SUFFIX
    handle = open(tmp_path, 'wb')
    try:
        handle.write(data)
        handle.flush()
        try:
            os.fsync(handle.fileno())
        except Exception:
            pass
    finally:
        handle.close()
    replace = getattr(os, 'replace', None)
    if replace is not None:
        replace(tmp_path, path)
    else:  # Python 2.7: os.rename does not overwrite on Windows
        if os.path.exists(path):
            try:
                os.remove(path)
            except Exception:
                pass
        os.rename(tmp_path, path)


def sha256_bytes(data):
    return hashlib.sha256(data).hexdigest()


def sha256_file(path):
    digest = hashlib.sha256()
    handle = open(path, 'rb')
    try:
        while True:
            chunk = handle.read(1024 * 1024)
            if not chunk:
                break
            digest.update(chunk)
    finally:
        handle.close()
    return digest.hexdigest()


def file_evidence(path):
    if not os.path.isfile(path):
        return None
    return {
        'path': to_text(path),
        'length': os.path.getsize(path),
        'sha256': sha256_file(path),
    }


def code_hash(declaration, implementation):
    """Hash of one POU code state; matches upstream set_pou_code semantics."""
    payload = (to_text(declaration) + u'\0' + to_text(implementation)).encode('utf-8')
    return sha256_bytes(payload)


def normalize_newlines(text):
    return to_text(text).replace(u'\r\n', u'\n').replace(u'\r', u'\n')


def is_inside(root, candidate):
    root_norm = normalize_path(root)
    candidate_norm = normalize_path(candidate)
    if candidate_norm == root_norm:
        return True
    prefix = root_norm if root_norm.endswith(os.sep) else root_norm + os.sep
    return candidate_norm.startswith(prefix)


def link_in_path(root, candidate):
    """Return the first component between root and candidate that is a link.

    ``os.path.islink`` misses Windows junctions, so a realpath comparison is
    used instead: any component that resolves elsewhere is rejected.
    """
    root_norm = normalize_path(root)
    candidate_norm = normalize_path(candidate)
    if not candidate_norm.startswith(root_norm):
        return candidate_norm
    remainder = candidate_norm[len(root_norm):]
    parts = [part for part in remainder.split(os.sep) if part]
    current = root_norm
    for part in parts:
        current = os.path.join(current, part)
        try:
            real = os.path.realpath(current)
        except Exception:
            return current
        if normalize_path(real) != normalize_path(current):
            return current
    return None


def guid_key(value):
    """Comparable form of a GUID: lower case, no braces."""
    text = to_text(value).strip().lower()
    if text.startswith(u'{') and text.endswith(u'}'):
        text = text[1:-1]
    return text


def is_hex_digest(value):
    text = to_text(value).strip().lower()
    if len(text) != 64:
        return False
    for character in text:
        if character not in _HEX_DIGITS:
            return False
    return True


# ---------------------------------------------------------------------------
# Result envelope (camelCase ReuseResult)
# ---------------------------------------------------------------------------

class DriverError(Exception):
    """Fail-closed driver error carrying a stable machine code."""

    def __init__(self, code, message, data=None, outcome_unknown=False):
        Exception.__init__(self, to_text(message))
        self.code = to_text(code)
        self.message = to_text(message)
        self.data = data or {}
        self.outcome_unknown = bool(outcome_unknown)


def ok_result(code, message, data=None):
    return {
        'success': True,
        'code': to_text(code),
        'message': to_text(message),
        'data': data or {},
        'outcomeUnknown': False,
        'nativeCompiled': False,
    }


def fail_result(code, message, data=None, outcome_unknown=False):
    return {
        'success': False,
        'code': to_text(code),
        'message': to_text(message),
        'data': data or {},
        'outcomeUnknown': bool(outcome_unknown),
        'nativeCompiled': False,
    }


# ---------------------------------------------------------------------------
# Request validation
# ---------------------------------------------------------------------------

def parse_request(request):
    if not isinstance(request, dict):
        raise DriverError('BAD_REQUEST', 'Request must be a JSON object.')
    unknown = [key for key in request.keys() if key not in REQUEST_FIELDS]
    if unknown:
        raise DriverError('BAD_REQUEST',
                          'Unsupported request field(s): %s' % ', '.join(sorted(to_text(k) for k in unknown)))
    operation = request.get('operation')
    if not isinstance(operation, _TEXT_TYPE) or not operation:
        raise DriverError('BAD_REQUEST', 'operation must be a non-empty string.')
    if operation not in SUPPORTED_OPERATIONS:
        raise DriverError('BAD_REQUEST',
                          'Unsupported operation %r; allowed: %s' % (operation, ', '.join(SUPPORTED_OPERATIONS)))
    project_path = request.get('projectPath')
    if not isinstance(project_path, _TEXT_TYPE) or not project_path.strip():
        raise DriverError('BAD_REQUEST', 'projectPath must be a non-empty string.')
    arguments = request.get('arguments')
    if arguments is None:
        arguments = {}
    if not isinstance(arguments, dict):
        raise DriverError('BAD_REQUEST', 'arguments must be a JSON object.')
    request_id = request.get('requestId')
    if request_id is not None and not isinstance(request_id, _TEXT_TYPE):
        raise DriverError('BAD_REQUEST', 'requestId must be a string when present.')
    return operation, to_text(project_path).strip(), arguments, request_id


def require_argument(arguments, name, allow_empty=False):
    if name not in arguments:
        raise DriverError('BAD_REQUEST', 'arguments.%s is required.' % name)
    value = arguments.get(name)
    if not isinstance(value, _TEXT_TYPE):
        raise DriverError('BAD_REQUEST', 'arguments.%s must be a string.' % name)
    if not allow_empty and not value.strip():
        raise DriverError('BAD_REQUEST', 'arguments.%s must not be empty.' % name)
    return value


def reject_unknown_arguments(arguments, allowed):
    unknown = [key for key in arguments.keys() if key not in allowed]
    if unknown:
        raise DriverError('BAD_REQUEST',
                          'Unsupported argument(s): %s' % ', '.join(sorted(to_text(k) for k in unknown)))


# ---------------------------------------------------------------------------
# ScriptEngine access helpers
# ---------------------------------------------------------------------------

def load_engine():
    try:
        import scriptengine  # noqa: F401  (only available inside the IDE)
    except Exception:
        return None
    return scriptengine


def _safe_attr(target, name):
    try:
        return getattr(target, name)
    except Exception:
        return None


def _object_name(obj):
    getter = _safe_attr(obj, 'get_name')
    if getter is None:
        return None
    try:
        return to_text(getter())
    except Exception:
        return None


def _object_children(obj, recursive=False):
    getter = _safe_attr(obj, 'get_children')
    if getter is None:
        return []
    try:
        return list(getter(recursive))
    except TypeError:
        try:
            return list(getter())
        except Exception:
            return []
    except Exception:
        return []


def primary_project(engine):
    """Return the current primary project, or None. Never opens anything."""
    projects = _safe_attr(engine, 'projects')
    if projects is None:
        return None
    try:
        return projects.primary
    except Exception:
        return None


def collect_version_evidence(engine, project=None):
    """Best-effort version evidence; unverified probes stay explicitly null."""
    evidence = {
        'pythonVersion': to_text(sys.version),
        'scriptEngineModule': to_text(_safe_attr(engine, '__name__')),
        'scriptEngineFile': None,
        'ideVersion': None,
        'projectName': None,
        'projectObjectType': None,
        'probes': [],
    }
    module_file = _safe_attr(engine, '__file__')
    if module_file is not None:
        evidence['scriptEngineFile'] = to_text(module_file)
    system = _safe_attr(engine, 'system')
    for probe_name, target, attribute in (
            ('system.get_version', system, 'get_version'),
            ('system.get_version_info', system, 'get_version_info'),
            ('system.version', system, 'version'),
    ):
        if target is None:
            evidence['probes'].append({'probe': probe_name, 'value': None, 'error': 'no script_engine.system'})
            continue
        member = _safe_attr(target, attribute)
        if member is None:
            evidence['probes'].append({'probe': probe_name, 'value': None, 'error': 'attribute absent'})
            continue
        try:
            value = member() if callable(member) else member
        except Exception as error:
            evidence['probes'].append({'probe': probe_name, 'value': None,
                                       'error': '%s: %s' % (type(error).__name__, error)})
            continue
        text = to_text(value) or None
        evidence['probes'].append({'probe': probe_name, 'value': text, 'error': None})
        if text and evidence['ideVersion'] is None:
            evidence['ideVersion'] = text
    if project is not None:
        evidence['projectName'] = _object_name(project)
        try:
            evidence['projectObjectType'] = to_text(type(project).__name__)
        except Exception:
            evidence['projectObjectType'] = None
    return evidence


def active_application(project):
    app = _safe_attr(project, 'active_application')
    return app


def application_children(project):
    found = []
    for child in _object_children(project, True):
        try:
            if bool(_safe_attr(child, 'is_application')):
                found.append(child)
        except Exception:
            continue
    return found


def is_library_project(project, project_path):
    if to_text(project_path).lower().endswith('.library'):
        return True
    for attribute in ('is_library', 'IsLibrary'):
        try:
            if bool(_safe_attr(project, attribute)):
                return True
        except Exception:
            continue
    return False


def open_working_copy(engine, project_path):
    """Open exactly ``project_path`` in a session that had no project open."""
    if not os.path.isfile(project_path):
        raise DriverError('PROJECT_NOT_FOUND', 'projectPath does not exist as a file: %s' % project_path)
    existing = primary_project(engine)
    if existing is not None:
        existing_path = _safe_attr(existing, 'path')
        raise DriverError(
            'SESSION_PRESENT',
            'The IDE already has a project open (%s); this driver only opens its own '
            'working copy and never attaches to an existing session.' % to_text(existing_path))
    projects = _safe_attr(engine, 'projects')
    if projects is None:
        raise DriverError('UNSUPPORTED_API', 'script_engine.projects is not available.')
    open_method = _safe_attr(projects, 'open')
    if open_method is None:
        raise DriverError('UNSUPPORTED_API', 'script_engine.projects.open is not available.')
    flags = None
    version_flags = _safe_attr(engine, 'VersionUpdateFlags')
    if version_flags is not None:
        no_updates = _safe_attr(version_flags, 'NoUpdates')
        silent = _safe_attr(version_flags, 'SilentMode')
        if no_updates is not None and silent is not None:
            try:
                flags = no_updates | silent
            except Exception:
                flags = None
    try:
        opened = open_method(project_path, update_flags=flags) if flags is not None \
            else open_method(project_path)
    except TypeError:
        opened = open_method(project_path)
    except Exception as error:
        raise DriverError('PROJECT_OPEN_FAILED',
                          'projects.open failed for %s: %s: %s'
                          % (project_path, type(error).__name__, error))
    if not opened:
        raise DriverError('PROJECT_OPEN_FAILED', 'projects.open returned no project for %s' % project_path)
    opened_path = _safe_attr(opened, 'path')
    if opened_path is None:
        raise DriverError('PROJECT_PATH_MISMATCH',
                          'The opened project exposes no path; refusing to continue without identity evidence.')
    if normalize_path(opened_path) != normalize_path(project_path):
        raise DriverError('PROJECT_PATH_MISMATCH',
                          'Opened project path %s does not match the requested working copy %s'
                          % (to_text(opened_path), project_path))
    current = primary_project(engine)
    if current is not None and normalize_path(_safe_attr(current, 'path') or '') != normalize_path(project_path):
        raise DriverError('PROJECT_PATH_MISMATCH',
                          'A different project became primary after open; refusing to operate on it.')
    return opened


# ---------------------------------------------------------------------------
# POU path resolution (upstream find_object_by_path.py, stricter)
# ---------------------------------------------------------------------------

def split_pou_path(pou_path):
    raw = to_text(pou_path).strip().strip(u'"\'')
    if not raw:
        raise DriverError('BAD_REQUEST', 'arguments.pouPath is empty.')
    candidate = raw.replace(u'\\', u'/').strip(u'/')
    if u'/' in candidate:
        return [part for part in candidate.split(u'/') if part], False
    return [candidate], True


def resolve_object(project, pou_path):
    """Resolve an exact object path. Ambiguity is an error, never a guess."""
    parts, dotted = split_pou_path(pou_path)
    attempts = [parts]
    if dotted and u'.' in parts[0]:
        # A dot may separate path segments OR belong to a single object name
        # (for example a namespaced type). Try the literal name first, then the
        # dotted split, and never merge the two outcomes.
        attempts.append([part for part in parts[0].split(u'.') if part])

    last_error = None
    for attempt in attempts:
        found, error = _walk_object_path(project, attempt)
        if error is None:
            return found
        if last_error is None:
            last_error = error
    raise last_error if last_error is not None else DriverError('POU_NOT_FOUND', 'POU not found.')


def _walk_object_path(project, parts):
    if not parts:
        return None, DriverError('BAD_REQUEST', 'pouPath resolves to no path segment.')
    current = project
    app = active_application(project)
    app_name = _object_name(app) if app is not None else None
    remaining = list(parts)
    if app is not None and app_name and remaining[0].lower() == app_name.lower():
        current = app
        remaining = remaining[1:]
    if not remaining:
        return current, None
    for index in range(len(remaining)):
        segment = remaining[index]
        children = _object_children(current, False)
        exact = [child for child in children if _object_name(child) == segment]
        if len(exact) == 0:
            folded = [child for child in children
                      if (_object_name(child) or u'').lower() == segment.lower()]
            parent_name = _object_name(current) or u'<root>'
            if folded:
                return None, DriverError(
                    'POU_NOT_FOUND',
                    'Path segment %r not found under %r; a case-insensitive match exists, '
                    'but pouPath must match exactly.' % (segment, parent_name))
            return None, DriverError(
                'POU_NOT_FOUND',
                'Path segment %r not found under %r.' % (segment, parent_name))
        if len(exact) > 1:
            return None, DriverError(
                'AMBIGUOUS_POU_PATH',
                'Path segment %r matches %d objects under %r; refusing to guess.'
                % (segment, len(exact), _object_name(current) or u'<root>'))
        current = exact[0]
    if _object_name(current) != remaining[-1]:
        return None, DriverError(
            'POU_NOT_FOUND',
            'Traversal ended on %r but the expected final segment was %r.'
            % (_object_name(current), remaining[-1]))
    return current, None


def read_code_section(obj, attribute):
    part = _safe_attr(obj, attribute)
    if part is None:
        return None, None
    text = _safe_attr(part, 'text')
    return part, to_text(text)


def read_pou_state(obj):
    part_decl, declaration = read_code_section(obj, 'textual_declaration')
    part_impl, implementation = read_code_section(obj, 'textual_implementation')
    return {
        'partDeclaration': part_decl,
        'partImplementation': part_impl,
        'declaration': declaration if declaration is not None else u'',
        'implementation': implementation if implementation is not None else u'',
        'hasDeclaration': part_decl is not None,
        'hasImplementation': part_impl is not None,
    }


def implementation_kind(state, obj):
    if state['implementation'].strip():
        return 'textual'
    executable = state['hasImplementation'] or bool(_safe_attr(obj, 'is_pou'))
    if not executable:
        return 'declaration_only'
    return 'unverified_nontextual'


# ---------------------------------------------------------------------------
# Driver context
# ---------------------------------------------------------------------------

class DriverContext(object):
    def __init__(self, engine, project, project_path, arguments, request_id=None,
                 evidence_path=None):
        self.engine = engine
        self.project = project
        self.project_path = project_path
        self.arguments = arguments
        self.request_id = request_id
        self.evidence_path = evidence_path
        self.warnings = []
        self._version_evidence = None
        self.project_file_before = file_evidence(project_path)

    def warn(self, message):
        self.warnings.append(to_text(message))

    def version_evidence(self):
        if self._version_evidence is None:
            self._version_evidence = collect_version_evidence(self.engine, self.project)
        return self._version_evidence

    def base_data(self, operation):
        data = {
            'operation': operation,
            'projectPath': self.project_path,
            'versionEvidence': self.version_evidence(),
            'projectFileBefore': self.project_file_before,
            'warnings': list(self.warnings),
        }
        if self.request_id is not None:
            data['requestId'] = self.request_id
        return data

    def finish(self, operation, data):
        data['projectFileAfter'] = file_evidence(self.project_path)
        data['warnings'] = list(self.warnings)
        return data


# ---------------------------------------------------------------------------
# Operations
# ---------------------------------------------------------------------------

def op_inspect(context):
    reject_unknown_arguments(context.arguments, INSPECT_ARGUMENTS)
    project = context.project
    applications = []
    for app in application_children(project):
        applications.append({'name': _object_name(app), 'isApplication': True})
    active = active_application(project)
    active_name = _object_name(active) if active is not None else None
    library = is_library_project(project, context.project_path)
    if library:
        kind = 'library'
    elif applications or active is not None:
        kind = 'application'
    else:
        kind = 'unknown'
    if active is None and len(applications) > 1:
        context.warn('Multiple applications and no active application; compile will refuse to guess.')
    if kind == 'unknown':
        context.warn('No application node and no library marker; compile cannot select a target.')
    data = context.base_data(OPERATION_INSPECT)
    data['projectName'] = _object_name(project)
    data['projectKind'] = kind
    data['applications'] = applications
    data['activeApplication'] = active_name
    data['applicationCount'] = len(applications)
    data['topLevelObjectCount'] = len(_object_children(project, False))
    data['archiveApiAvailable'] = any(
        _safe_attr(project, name) is not None for name in EXPORT_SAVE_METHODS)
    data['sourceScope'] = 'current_ide_memory'
    context.finish(OPERATION_INSPECT, data)
    return ok_result('OK', 'Project inspected (read-only).', data)


def op_read_pou(context):
    reject_unknown_arguments(context.arguments, READ_ARGUMENTS)
    pou_path = require_argument(context.arguments, 'pouPath')
    obj = resolve_object(context.project, pou_path)
    state = read_pou_state(obj)
    kind = implementation_kind(state, obj)
    data = context.base_data(OPERATION_READ_POU)
    data['pouPath'] = pou_path
    data['objectName'] = _object_name(obj)
    data['declaration'] = state['declaration']
    data['implementation'] = state['implementation']
    data['hash'] = code_hash(state['declaration'], state['implementation'])
    data['implementationKind'] = kind
    data['sourceScope'] = 'current_ide_memory'
    if kind == 'textual':
        data['coverage'] = {'complete': True, 'interpretation': 'source_only_not_executed'}
    else:
        # Never claim an empty body is complete; a graphical body was not read.
        data['coverage'] = {
            'complete': False,
            'reason': 'Implementation is %s; this driver does not export native/graphical '
                      'source and does not treat an empty body as verified code.' % kind,
        }
        context.warn('POU implementation is %s; coverage.complete is false.' % kind)
    context.finish(OPERATION_READ_POU, data)
    return ok_result('OK', 'POU read (read-only, nothing saved).', data)


def op_set_pou_code(context):
    reject_unknown_arguments(context.arguments, SET_ARGUMENTS)
    pou_path = require_argument(context.arguments, 'pouPath')
    expected_hash = require_argument(context.arguments, 'expectedHash').strip().lower()
    if not is_hex_digest(expected_hash):
        raise DriverError('BAD_REQUEST', 'arguments.expectedHash must be a 64 character SHA-256 hex digest.')
    declaration = context.arguments.get('declaration')
    implementation = context.arguments.get('implementation')
    if declaration is None and implementation is None:
        raise DriverError('BAD_REQUEST', 'At least one of arguments.declaration or arguments.implementation is required.')
    for name, value in (('declaration', declaration), ('implementation', implementation)):
        if value is not None and not isinstance(value, _TEXT_TYPE):
            raise DriverError('BAD_REQUEST', 'arguments.%s must be a string.' % name)

    obj = resolve_object(context.project, pou_path)
    state = read_pou_state(obj)
    current_hash = code_hash(state['declaration'], state['implementation'])
    if current_hash != expected_hash:
        raise DriverError(
            'STALE_WRITE',
            'POU changed since it was read; re-read before editing.',
            {'pouPath': pou_path, 'expectedHash': expected_hash, 'currentHash': current_hash})

    changes = []
    if declaration is not None:
        part = state['partDeclaration']
        if part is None or not hasattr(part, 'replace'):
            raise DriverError('UNSUPPORTED_API', 'textual_declaration is not replaceable on this object.')
        changes.append((part, state['declaration'], to_text(declaration), 'declaration'))
    if implementation is not None:
        part = state['partImplementation']
        if part is None or not hasattr(part, 'replace'):
            raise DriverError('UNSUPPORTED_API', 'textual_implementation is not replaceable on this object.')
        changes.append((part, state['implementation'], to_text(implementation), 'implementation'))
    if not changes:
        raise DriverError('BAD_REQUEST', 'No code section to update.')

    applied = []
    try:
        for part, old_text, new_text, label in changes:
            part.replace(new_text)
            applied.append((part, old_text, new_text, label))
            stored = _safe_attr(part, 'text')
            if stored is None:
                raise DriverError('READBACK_MISMATCH',
                                  'No readback text for %s after replace().' % label)
            if normalize_newlines(to_text(stored)) != normalize_newlines(new_text):
                raise DriverError('READBACK_MISMATCH',
                                  'The IDE did not store %s as requested.' % label)
        context.project.save()
    except Exception as error:
        rollback_errors = []
        for part, old_text, _new_text, label in reversed(applied):
            try:
                part.replace(old_text)
                stored = _safe_attr(part, 'text')
                if stored is None or normalize_newlines(to_text(stored)) != normalize_newlines(old_text):
                    rollback_errors.append('%s: rollback readback mismatch' % label)
            except Exception as rollback_error:
                rollback_errors.append('%s: %s: %s'
                                       % (label, type(rollback_error).__name__, rollback_error))
        rollback_saved = False
        if applied:
            try:
                context.project.save()
                rollback_saved = True
            except Exception as save_error:
                rollback_errors.append('rollback save: %s: %s' % (type(save_error).__name__, save_error))
        after = read_pou_state(obj)
        after_hash = code_hash(after['declaration'], after['implementation'])
        detail = {
            'pouPath': pou_path,
            'appliedSections': [item[3] for item in applied],
            'rollbackErrors': rollback_errors,
            'rollbackSaved': rollback_saved,
            'hashAfterRollback': after_hash,
            'restored': after_hash == current_hash,
            'cause': '%s: %s' % (type(error).__name__, to_text(error)),
        }
        if rollback_errors or not detail['restored']:
            raise DriverError(
                'WRITE_FAILED_ROLLBACK_INCOMPLETE',
                'Write failed and the rollback could not be proven complete: %s' % to_text(error),
                detail)
        raise DriverError(
            'WRITE_FAILED_ROLLED_BACK',
            'Write failed; original code was restored: %s' % to_text(error),
            detail)

    after = read_pou_state(obj)
    new_hash = code_hash(after['declaration'], after['implementation'])
    data = context.base_data(OPERATION_SET_POU_CODE)
    data['pouPath'] = pou_path
    data['previousHash'] = current_hash
    data['hash'] = new_hash
    data['declarationUpdated'] = declaration is not None
    data['implementationUpdated'] = implementation is not None
    data['readbackVerified'] = True
    data['saved'] = True
    data['declaration'] = after['declaration']
    data['implementation'] = after['implementation']
    context.finish(OPERATION_SET_POU_CODE, data)
    return ok_result('OK', 'POU code written, read back and saved.', data)


def select_compile_target(project, project_path):
    app = active_application(project)
    if app is not None:
        return app, 'application', None
    candidates = application_children(project)
    if len(candidates) > 1:
        names = [_object_name(item) for item in candidates]
        raise DriverError(
            'COMPILE_TARGET_AMBIGUOUS',
            'Multiple applications (%s) and no active application; select the intended '
            'application in the IDE. This driver does not guess.' % ', '.join(to_text(n) for n in names),
            {'applications': names})
    if len(candidates) == 1:
        return candidates[0], 'application', 'No active application; the only application node was used.'
    if is_library_project(project, project_path):
        return project, 'library', None
    raise DriverError('COMPILE_TARGET_MISSING',
                      'No application node and no library marker in %s.' % project_path)


def discover_message_categories(engine):
    """Return (categories, source) where categories is [(guid, name), ...]."""
    categories = []
    source = 'dynamic'
    system = _safe_attr(engine, 'system')
    enumerated = None
    if system is not None and _safe_attr(system, 'get_message_categories') is not None:
        try:
            enumerated = system.get_message_categories()
        except Exception:
            enumerated = None
    if enumerated is not None:
        for item in enumerated:
            guid = None
            name = None
            if _safe_attr(item, 'guid') is not None:
                guid = _safe_attr(item, 'guid')
                name = _safe_attr(item, 'description') or _safe_attr(item, 'name')
            elif isinstance(item, (tuple, list)) and len(item) > 0:
                guid = item[0]
                if len(item) > 1:
                    name = item[1]
            else:
                guid = item
            if guid is None:
                continue
            if name is None:
                name = _category_description(engine, guid)
            categories.append((guid, to_text(name)))
    if not categories:
        source = 'fallback'
        guid_factory = _safe_attr(engine, 'Guid')
        for guid_text in COMPILE_CATEGORY_GUIDS:
            guid = None
            if guid_factory is not None:
                try:
                    guid = guid_factory('{%s}' % guid_text)
                except Exception:
                    guid = None
            if guid is None:
                guid = guid_text
            categories.append((guid, _category_description(engine, guid)))
    return categories, source


def _category_description(engine, guid):
    system = _safe_attr(engine, 'system')
    getter = _safe_attr(system, 'get_message_category_description')
    if getter is not None:
        try:
            text = to_text(getter(guid))
            if text:
                return text
        except Exception:
            pass
    return to_text(guid)


def _severity_labels(engine):
    labels = {}
    severity = _safe_attr(engine, 'Severity')
    if severity is None:
        return labels
    for attribute, label in (('FatalError', 'fatal'), ('Error', 'error'),
                             ('Warning', 'warning'), ('Information', 'info'),
                             ('Text', 'text')):
        member = _safe_attr(severity, attribute)
        if member is None:
            continue
        try:
            labels[member] = label
        except Exception:
            continue
    return labels


def severity_text(value, labels):
    try:
        if value in labels:
            return labels[value]
    except Exception:
        pass
    normalized = to_text(value).strip().lower()
    for token, label in (('fatal', 'fatal'), ('error', 'error'), ('warning', 'warning'),
                         ('information', 'info'), ('info', 'info'), ('text', 'text')):
        if token in normalized:
            return label
    return 'unknown'


def _message_field(message, names):
    for name in names:
        value = _safe_attr(message, name)
        if value is not None:
            return value
    return None


def build_diagnostic(message, category_name, severity, labels):
    text = _message_field(message, ('text', 'message'))
    if text is None:
        text = to_text(message)
    code = None
    prefix = _message_field(message, ('prefix',))
    number = _message_field(message, ('number',))
    if prefix is not None and number is not None:
        code = u'%s%s' % (to_text(prefix), to_text(number))
    file_value = _message_field(message, ('object_name', 'source'))
    file_text = to_text(file_value) if file_value is not None else None
    line_value = _message_field(message, ('line_number', 'position'))
    line_number = None
    if line_value is not None:
        try:
            line_number = int(line_value)
        except Exception:
            line_number = None
    position_text = _message_field(message, ('position_text',))

    raw_parts = [u'[%s]' % category_name]
    if code:
        raw_parts.append(u'%s:' % code)
    raw_parts.append(to_text(text))
    if file_text:
        raw_parts.append(u'@ %s' % file_text)
    if position_text is not None:
        raw_parts.append(u'(%s)' % to_text(position_text))
    elif line_number is not None:
        raw_parts.append(u'(line %d)' % line_number)

    return {
        'severity': severity,
        'message': to_text(text),
        'file': file_text,
        'line': line_number,
        'rawDiagnostic': u' '.join(raw_parts),
        'category': category_name,
        'code': code,
    }


def trigger_build(target, kind, context):
    """Invoke the compile entry point. Returns True when a build was invoked."""
    build_invoked = False
    if kind == 'application':
        for method_name in ('clean', 'clean_all'):
            method = _safe_attr(target, method_name)
            if method is None:
                continue
            try:
                method()
            except Exception as error:
                context.warn('%s() raised: %s' % (method_name, to_text(error)))
        for method_name in ('build', 'generate_code'):
            method = _safe_attr(target, method_name)
            if method is None:
                continue
            try:
                method()
                build_invoked = True
            except Exception as error:
                context.warn('%s() raised: %s' % (method_name, to_text(error)))
        return build_invoked

    for method_name in LIBRARY_POOL_METHODS:
        method = _safe_attr(target, method_name)
        if method is None:
            continue
        try:
            method()
            return True
        except Exception as error:
            context.warn('%s() raised: %s' % (method_name, to_text(error)))
    checked = 0
    for child in _object_children(target, True):
        if bool(_safe_attr(child, 'is_folder')):
            continue
        for verb in ('check', 'compile', 'build'):
            method = _safe_attr(child, verb)
            if method is None:
                continue
            try:
                method()
                checked += 1
                build_invoked = True
            except Exception:
                pass
            break
    if checked:
        context.warn('Library compile fell back to per-object checks (%d objects).' % checked)
    return build_invoked


def op_compile(context):
    reject_unknown_arguments(context.arguments, ())
    project = context.project
    target, kind, selection_warning = select_compile_target(project, context.project_path)
    if selection_warning:
        context.warn(selection_warning)
    target_name = _object_name(target) or u'(unnamed)'

    dirty = _safe_attr(project, 'dirty')
    if dirty and _safe_attr(project, 'save') is not None:
        try:
            project.save()
        except Exception as error:
            raise DriverError('COMPILE_PRECHECK_FAILED',
                              'Pre-build save failed: %s: %s' % (type(error).__name__, error))

    categories, category_source = discover_message_categories(context.engine)
    if not categories:
        raise DriverError('COMPILE_DIAGNOSTICS_INCOMPLETE',
                          'No compiler message categories are available; a clean build cannot be verified.')
    system = _safe_attr(context.engine, 'system')
    clear_messages = _safe_attr(system, 'clear_messages')
    if clear_messages is not None:
        for guid, name in categories:
            try:
                clear_messages(guid)
            except Exception as error:
                context.warn('clear_messages(%s) failed: %s' % (name, to_text(error)))
    else:
        raise DriverError('COMPILE_DIAGNOSTICS_INCOMPLETE',
                          'script_engine.system.clear_messages is unavailable; stale diagnostics '
                          'cannot be excluded.')

    if not trigger_build(target, kind, context):
        raise DriverError('UNSUPPORTED_API',
                          'Target %r (kind=%s) exposes no compile entry point.' % (target_name, kind))

    # A build can activate categories that did not exist before it ran.
    try:
        refreshed, _source = discover_message_categories(context.engine)
    except Exception as error:
        raise DriverError('COMPILE_DIAGNOSTICS_INCOMPLETE',
                          'Cannot refresh compiler message categories: %s: %s'
                          % (type(error).__name__, error))
    known = set(guid_key(item[0]) for item in categories)
    for guid, name in refreshed:
        if guid_key(guid) not in known:
            categories.append((guid, name))
            known.add(guid_key(guid))

    labels = _severity_labels(context.engine)
    get_message_objects = _safe_attr(system, 'get_message_objects')
    if get_message_objects is None:
        raise DriverError('COMPILE_DIAGNOSTICS_INCOMPLETE',
                          'script_engine.system.get_message_objects is unavailable.')

    diagnostics = []
    seen = set()
    collection_errors = []
    collection_ok = False
    build_category_seen = False
    severity_histogram = {}
    total_messages = 0
    for guid, name in categories:
        try:
            messages = get_message_objects(guid)
        except Exception as error:
            collection_errors.append('category %s could not be read: %s' % (name, to_text(error)))
            continue
        if messages is None:
            collection_errors.append('category %s returned no message collection' % name)
            continue
        collection_ok = True
        if guid_key(guid) == guid_key(BUILD_CATEGORY_GUID):
            build_category_seen = True
        for message in messages:
            total_messages += 1
            severity = severity_text(_safe_attr(message, 'severity'), labels)
            severity_histogram[severity] = severity_histogram.get(severity, 0) + 1
            if severity in ('info', 'text'):
                continue
            if severity == 'unknown':
                collection_errors.append('unknown compiler severity encountered in category %s' % name)
                continue
            diagnostic = build_diagnostic(message, name, severity, labels)
            key = (diagnostic['message'], diagnostic['file'], diagnostic['line'],
                   diagnostic['rawDiagnostic'], diagnostic['severity'])
            if key in seen:
                continue
            seen.add(key)
            diagnostics.append(diagnostic)

    if kind == 'application' and not build_category_seen:
        collection_errors.append('no Build-category diagnostics were observed; compilation '
                                 'cannot be verified')
    if not collection_ok:
        collection_errors.append('no message category could be read')

    evidence = {
        'operation': OPERATION_COMPILE,
        'projectPath': context.project_path,
        'targetName': target_name,
        'targetKind': kind,
        'categorySource': category_source,
        'categoriesScanned': [to_text(item[1]) for item in categories],
        'totalMessagesObserved': total_messages,
        'severityHistogram': severity_histogram,
        'diagnostics': diagnostics,
        'collectionErrors': collection_errors,
        'versionEvidence': context.version_evidence(),
    }
    artifacts = []
    if context.evidence_path:
        try:
            write_json_atomic(context.evidence_path, evidence)
            artifacts.append({
                'relativePath': os.path.basename(context.evidence_path),
                'length': os.path.getsize(context.evidence_path),
                'sha256': sha256_file(context.evidence_path),
            })
        except Exception as error:
            context.warn('Could not write compile evidence artifact: %s' % to_text(error))

    error_count = 0
    warning_count = 0
    for diagnostic in diagnostics:
        if diagnostic['severity'] in FAILING_SEVERITIES:
            error_count += 1
        elif diagnostic['severity'] == 'warning':
            warning_count += 1

    data = context.base_data(OPERATION_COMPILE)
    data['targetName'] = target_name
    data['targetKind'] = kind
    data['categorySource'] = category_source
    data['categoriesScanned'] = [to_text(item[1]) for item in categories]
    data['totalMessagesObserved'] = total_messages
    data['completionObserved'] = bool(collection_ok and build_category_seen)
    data['diagnosticsComplete'] = not collection_errors
    data['diagnostics'] = diagnostics
    data['errorCount'] = error_count
    data['warningCount'] = warning_count
    data['severityHistogram'] = severity_histogram
    data['collectionErrors'] = collection_errors
    data['artifacts'] = artifacts
    data['nativeCompiled'] = False
    data['nativeCompiledReason'] = ('Diagnostics only. No compiler/loader artefact was inspected, '
                                    'so this driver never claims a native build.')
    context.finish(OPERATION_COMPILE, data)

    if collection_errors:
        raise DriverError('COMPILE_DIAGNOSTICS_INCOMPLETE',
                          'Compiler diagnostics are incomplete; build outcome is unknown: %s'
                          % '; '.join(collection_errors), data)
    if error_count > 0:
        return fail_result('COMPILE_FAILED',
                           'Compilation reported %d error(s).' % error_count, data)
    return ok_result('OK', 'Compilation completed with no errors.', data)


def op_export(context):
    reject_unknown_arguments(context.arguments, EXPORT_ARGUMENTS)
    output_path = require_argument(context.arguments, 'outputPath')
    export_root = os.path.dirname(os.path.abspath(context.project_path))
    if not is_inside(export_root, output_path):
        raise DriverError('EXPORT_PATH_REJECTED',
                          'outputPath must stay inside the working copy %s.' % export_root)
    if normalize_path(output_path) == normalize_path(context.project_path):
        raise DriverError('EXPORT_PATH_REJECTED', 'outputPath must not be the project file itself.')
    if normalize_path(output_path) == normalize_path(export_root):
        raise DriverError('EXPORT_PATH_REJECTED', 'outputPath must not be the working copy directory.')
    linked = link_in_path(export_root, output_path)
    if linked is not None:
        raise DriverError('EXPORT_PATH_REJECTED',
                          'outputPath traverses a link or junction: %s' % to_text(linked))
    if os.path.exists(output_path):
        raise DriverError('EXPORT_PATH_REJECTED',
                          'outputPath already exists; this driver never overwrites an artifact.')
    if os.path.isdir(output_path):
        raise DriverError('EXPORT_PATH_REJECTED', 'outputPath is a directory.')

    project = context.project
    save_method = None
    for name in EXPORT_SAVE_METHODS:
        candidate = _safe_attr(project, name)
        if candidate is not None:
            save_method = (name, candidate)
            break
    if save_method is None:
        raise DriverError('UNSUPPORTED_API',
                          'No archive export method on the project object (tried: %s).'
                          % ', '.join(EXPORT_SAVE_METHODS))

    if _safe_attr(project, 'dirty') and _safe_attr(project, 'save') is not None:
        try:
            project.save()
        except Exception as error:
            raise DriverError('EXPORT_FAILED',
                              'Cannot export unsaved state: %s: %s' % (type(error).__name__, error))

    parent = os.path.dirname(os.path.abspath(output_path))
    if parent and not os.path.isdir(parent):
        try:
            os.makedirs(parent)
        except Exception as error:
            raise DriverError('EXPORT_FAILED', 'Cannot create output directory: %s' % to_text(error))
        if not is_inside(export_root, parent) or link_in_path(export_root, parent) is not None:
            raise DriverError('EXPORT_PATH_REJECTED', 'Created output directory escaped the working copy.')

    comment = context.arguments.get('comment')
    if comment is not None and not isinstance(comment, _TEXT_TYPE):
        raise DriverError('BAD_REQUEST', 'arguments.comment must be a string when present.')
    try:
        if comment:
            save_method[1](output_path, comment)
        else:
            save_method[1](output_path)
    except TypeError:
        save_method[1](output_path)
    except Exception as error:
        raise DriverError('EXPORT_FAILED',
                          '%s failed: %s: %s' % (save_method[0], type(error).__name__, error))
    if not os.path.isfile(output_path):
        raise DriverError('EXPORT_FAILED',
                          '%s returned without error but %s does not exist.'
                          % (save_method[0], output_path))

    evidence = file_evidence(output_path)
    data = context.base_data(OPERATION_EXPORT)
    data['outputPath'] = output_path
    data['archivePath'] = output_path
    data['length'] = evidence['length']
    data['sha256'] = evidence['sha256']
    data['method'] = save_method[0]
    data['comment'] = to_text(comment) if comment else None
    data['artifacts'] = [{
        'relativePath': os.path.basename(output_path),
        'length': evidence['length'],
        'sha256': evidence['sha256'],
    }]
    context.finish(OPERATION_EXPORT, data)
    return ok_result('OK', 'Project archive exported.', data)


OPERATION_HANDLERS = {
    OPERATION_INSPECT: op_inspect,
    OPERATION_READ_POU: op_read_pou,
    OPERATION_SET_POU_CODE: op_set_pou_code,
    OPERATION_COMPILE: op_compile,
    OPERATION_EXPORT: op_export,
}


# ---------------------------------------------------------------------------
# Entry point
# ---------------------------------------------------------------------------

def run(request, engine=None, evidence_path=None):
    """Execute one request. Never raises; always returns a result envelope."""
    request_id = None
    try:
        operation, project_path, arguments, request_id = parse_request(request)
        if engine is None:
            engine = load_engine()
        if engine is None:
            raise DriverError('NO_ENGINE',
                              'scriptengine is not importable; this driver must run inside the '
                              'configured InoProShop ScriptEngine.')
        project = open_working_copy(engine, project_path)
        context = DriverContext(engine, project, project_path, arguments,
                                request_id=request_id, evidence_path=evidence_path)
        handler = OPERATION_HANDLERS[operation]
        return handler(context)
    except DriverError as error:
        data = dict(error.data) if error.data else {}
        if request_id is not None:
            data['requestId'] = request_id
        return fail_result(error.code, error.message, data, error.outcome_unknown)
    except Exception as error:
        detail = traceback.format_exc()
        data = {'exception': '%s: %s' % (type(error).__name__, to_text(error)),
                'traceback': to_text(detail)}
        if request_id is not None:
            data['requestId'] = request_id
        return fail_result('INTERNAL_ERROR', 'Unhandled driver error: %s' % to_text(error), data)


def main(request_path=None, result_path=None, engine=None):
    """Read the request file, run it, write the result atomically. Returns exit code."""
    if request_path is None:
        request_path = os.environ.get(REQUEST_ENV_VAR)
    if result_path is None:
        result_path = os.environ.get(RESULT_ENV_VAR)
    if not result_path:
        # Nothing to publish into; fail without writing anywhere.
        return 2
    evidence_path = result_path + '.compile-evidence.json'
    try:
        if not request_path:
            result = fail_result('BAD_REQUEST', '%s is not set.' % REQUEST_ENV_VAR)
        else:
            try:
                request = read_json_file(request_path)
            except Exception as error:
                result = fail_result('BAD_REQUEST',
                                     'Cannot read request file %s: %s: %s'
                                     % (request_path, type(error).__name__, to_text(error)))
            else:
                result = run(request, engine=engine, evidence_path=evidence_path)
    except Exception as error:
        result = fail_result('INTERNAL_ERROR', 'Driver bootstrap failed: %s' % to_text(error),
                             {'traceback': to_text(traceback.format_exc())})
    try:
        write_json_atomic(result_path, result)
    except Exception:
        return 3
    return 0 if result.get('success') else 1


if os.environ.get(IMPORT_ONLY_ENV_VAR) != '1':
    _exit_code = main()
    if _exit_code:
        sys.exit(_exit_code)
