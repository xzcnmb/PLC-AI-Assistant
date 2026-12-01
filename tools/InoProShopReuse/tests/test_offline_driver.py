# -*- coding: utf-8 -*-
"""Mock-only tests for tools/InoProShopReuse/offline_driver.py.

Coverage is deliberately about *failure paths*: the driver must fail closed on
stale hashes, unproven readback, incomplete diagnostics, unknown severities and
path escape. Nothing here proves the real InoProShop ScriptEngine behaviour.
"""

import hashlib
import io
import json
import os
import re
import shutil
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
PACKAGE_ROOT = os.path.dirname(HERE)
for _candidate in (PACKAGE_ROOT, HERE):
    if _candidate not in sys.path:
        sys.path.insert(0, _candidate)

# Must be set before importing the driver: the driver self-starts when it is
# loaded by --runscript, and that behaviour is suppressed for tests.
os.environ['PLCMCP_INOPROSHOP_DRIVER_IMPORT_ONLY'] = '1'

import offline_driver as driver  # noqa: E402
import support  # noqa: E402

BUILD_GUID = driver.COMPILE_CATEGORY_GUIDS[0]
PRECOMPILE_GUID = driver.COMPILE_CATEGORY_GUIDS[2]
POU_PATH = 'Application/PLC_PRG'


class DriverTestCase(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp(prefix='plcmcp-inoproshop-test-')
        self.project_path = os.path.join(self.root, 'Demo.project')
        support.write_project_file(self.project_path)

    def tearDown(self):
        shutil.rmtree(self.root, ignore_errors=True)

    # -- fixtures ---------------------------------------------------------
    def engine(self, **kwargs):
        return support.build_engine(self.project_path, **kwargs)

    def request(self, operation, arguments=None, **extra):
        payload = {
            'operation': operation,
            'projectPath': self.project_path,
            'arguments': arguments if arguments is not None else {},
        }
        payload.update(extra)
        return payload

    def run_request(self, operation, arguments=None, engine=None, **extra):
        return driver.run(self.request(operation, arguments, **extra), engine=engine)

    def build_compile_engine(self, messages, categories=None, **kwargs):
        engine, project, app, pou = self.engine(**kwargs)
        guid = support.FakeGuid(BUILD_GUID)
        engine.system.categories = categories if categories is not None else [guid]
        engine.system.messages[str(guid)] = list(messages)
        return engine, project, app, pou

    def assert_failed(self, result, code):
        self.assertFalse(result['success'], result)
        self.assertEqual(result['code'], code, result.get('message'))
        self.assertFalse(result['nativeCompiled'])
        self.assertEqual(
            sorted(result.keys()),
            ['code', 'data', 'message', 'nativeCompiled', 'outcomeUnknown', 'success'])


class EnvelopeTests(DriverTestCase):
    def test_result_envelope_is_camel_case(self):
        engine, _project, _app, _pou = self.engine()
        result = self.run_request('inspect', engine=engine)
        self.assertTrue(result['success'], result)
        self.assertEqual(
            sorted(result.keys()),
            ['code', 'data', 'message', 'nativeCompiled', 'outcomeUnknown', 'success'])
        self.assertFalse(result['outcomeUnknown'])
        self.assertFalse(result['nativeCompiled'])

    def test_no_engine_is_reported_without_crashing(self):
        result = driver.run(self.request('inspect'), engine=None)
        self.assert_failed(result, 'NO_ENGINE')

    def test_unknown_operation_is_rejected(self):
        engine, _project, _app, _pou = self.engine()
        result = driver.run(
            {'operation': 'download', 'projectPath': self.project_path, 'arguments': {}},
            engine=engine)
        self.assert_failed(result, 'BAD_REQUEST')
        self.assertEqual(engine.projects.open_calls, [])

    def test_unknown_request_field_is_rejected(self):
        engine, _project, _app, _pou = self.engine()
        result = self.run_request('inspect', engine=engine, script='print 1')
        self.assert_failed(result, 'BAD_REQUEST')

    def test_unknown_argument_is_rejected(self):
        engine, _project, _app, _pou = self.engine()
        result = self.run_request('read_pou', {'pouPath': POU_PATH, 'eval': 'x'},
                                  engine=engine)
        self.assert_failed(result, 'BAD_REQUEST')

    def test_request_id_is_echoed_inside_data(self):
        engine, _project, _app, _pou = self.engine()
        result = self.run_request('inspect', engine=engine, requestId='req-1')
        self.assertTrue(result['success'], result)
        self.assertEqual(result['data']['requestId'], 'req-1')


class SessionTests(DriverTestCase):
    def test_existing_session_is_rejected_before_opening(self):
        engine, project, _app, _pou = self.engine()
        engine.projects.primary = project
        result = self.run_request('inspect', engine=engine)
        self.assert_failed(result, 'SESSION_PRESENT')
        self.assertEqual(engine.projects.open_calls, [])

    def test_missing_project_file_is_rejected(self):
        engine, _project, _app, _pou = self.engine()
        os.remove(self.project_path)
        result = self.run_request('inspect', engine=engine)
        self.assert_failed(result, 'PROJECT_NOT_FOUND')
        self.assertEqual(engine.projects.open_calls, [])

    def test_opened_project_path_mismatch_is_rejected(self):
        engine, project, _app, _pou = self.engine()
        project.path = os.path.join(self.root, 'Other.project')
        result = self.run_request('inspect', engine=engine)
        self.assert_failed(result, 'PROJECT_PATH_MISMATCH')

    def test_open_failure_is_reported(self):
        engine, _project, _app, _pou = self.engine()
        engine.projects.open_error = RuntimeError('locked by another process')
        result = self.run_request('inspect', engine=engine)
        self.assert_failed(result, 'PROJECT_OPEN_FAILED')

    def test_open_uses_no_updates_silent_flags(self):
        engine, _project, _app, _pou = self.engine()
        self.run_request('inspect', engine=engine)
        self.assertEqual(len(engine.projects.open_calls), 1)
        _path, flags = engine.projects.open_calls[0]
        self.assertEqual(flags, 1 | 2)


class InspectTests(DriverTestCase):
    def test_inspect_is_read_only_and_reports_applications(self):
        engine, project, _app, _pou = self.engine()
        result = self.run_request('inspect', engine=engine)
        self.assertTrue(result['success'], result)
        data = result['data']
        self.assertEqual(data['operation'], 'inspect')
        self.assertEqual(data['projectPath'], self.project_path)
        self.assertEqual(data['projectKind'], 'application')
        self.assertEqual([item['name'] for item in data['applications']], ['Application'])
        self.assertEqual(data['activeApplication'], 'Application')
        self.assertIn('versionEvidence', data)
        self.assertIn('pythonVersion', data['versionEvidence'])
        self.assertTrue(data['archiveApiAvailable'])
        self.assertEqual(project.save_calls, 0)

    def test_inspect_warns_when_multiple_applications_have_no_active_one(self):
        engine, _project, _app, _pou = self.engine(
            extra_applications=[support.FakeApplication('SecondApp')],
            active_application=False)
        result = self.run_request('inspect', engine=engine)
        self.assertTrue(result['success'], result)
        self.assertEqual(result['data']['applicationCount'], 2)
        self.assertIsNone(result['data']['activeApplication'])
        self.assertTrue(any('refuse to guess' in item for item in result['data']['warnings']))


class ReadPouTests(DriverTestCase):
    def test_read_pou_returns_code_hash_and_never_saves(self):
        engine, project, _app, pou = self.engine()
        result = self.run_request('read_pou', {'pouPath': POU_PATH}, engine=engine)
        self.assertTrue(result['success'], result)
        data = result['data']
        self.assertEqual(data['operation'], 'read_pou')
        self.assertEqual(data['pouPath'], POU_PATH)
        self.assertEqual(data['declaration'], pou.textual_declaration.text)
        self.assertEqual(data['implementation'], pou.textual_implementation.text)
        self.assertEqual(data['hash'],
                         driver.code_hash(pou.textual_declaration.text,
                                          pou.textual_implementation.text))
        self.assertEqual(data['implementationKind'], 'textual')
        self.assertTrue(data['coverage']['complete'])
        self.assertEqual(data['sourceScope'], 'current_ide_memory')
        self.assertEqual(project.save_calls, 0)
        self.assertEqual(pou.textual_declaration.replace_calls, [])
        self.assertEqual(pou.textual_implementation.replace_calls, [])

    def test_read_pou_accepts_dotted_path(self):
        engine, _project, _app, _pou = self.engine()
        result = self.run_request('read_pou', {'pouPath': 'Application.PLC_PRG'}, engine=engine)
        self.assertTrue(result['success'], result)
        self.assertEqual(result['data']['pouPath'], 'Application.PLC_PRG')

    def test_read_pou_rejects_unknown_path(self):
        engine, _project, _app, _pou = self.engine()
        result = self.run_request('read_pou', {'pouPath': 'Application/MISSING'}, engine=engine)
        self.assert_failed(result, 'POU_NOT_FOUND')

    def test_read_pou_rejects_case_only_mismatch(self):
        engine, _project, _app, _pou = self.engine()
        result = self.run_request('read_pou', {'pouPath': 'Application/plc_prg'}, engine=engine)
        self.assert_failed(result, 'POU_NOT_FOUND')
        self.assertIn('exactly', result['message'])

    def test_read_pou_rejects_ambiguous_segment(self):
        engine, _project, app, _pou = self.engine()
        app.add(support.FakePou('PLC_PRG', declaration=u'', implementation=u'x := 2;'))
        result = self.run_request('read_pou', {'pouPath': POU_PATH}, engine=engine)
        self.assert_failed(result, 'AMBIGUOUS_POU_PATH')

    def test_read_pou_marks_empty_implementation_as_incomplete(self):
        engine, _project, _app, _pou = self.engine(implementation=u'')
        result = self.run_request('read_pou', {'pouPath': POU_PATH}, engine=engine)
        self.assertTrue(result['success'], result)
        self.assertEqual(result['data']['implementationKind'], 'unverified_nontextual')
        self.assertFalse(result['data']['coverage']['complete'])
        self.assertTrue(result['data']['coverage']['reason'])

    def test_read_pou_requires_pou_path(self):
        engine, _project, _app, _pou = self.engine()
        result = self.run_request('read_pou', {}, engine=engine)
        self.assert_failed(result, 'BAD_REQUEST')


class SetPouCodeTests(DriverTestCase):
    def expected_hash(self, pou):
        return driver.code_hash(pou.textual_declaration.text,
                               pou.textual_implementation.text)

    def test_missing_expected_hash_is_rejected(self):
        engine, project, _app, _pou = self.engine()
        result = self.run_request('set_pou_code',
                                  {'pouPath': POU_PATH, 'implementation': u'x := 2;'},
                                  engine=engine)
        self.assert_failed(result, 'BAD_REQUEST')
        self.assertEqual(project.save_calls, 0)

    def test_malformed_expected_hash_is_rejected(self):
        engine, project, _app, _pou = self.engine()
        result = self.run_request(
            'set_pou_code',
            {'pouPath': POU_PATH, 'implementation': u'x := 2;', 'expectedHash': 'abc'},
            engine=engine)
        self.assert_failed(result, 'BAD_REQUEST')
        self.assertEqual(project.save_calls, 0)

    def test_missing_both_sections_is_rejected(self):
        engine, project, _app, pou = self.engine()
        result = self.run_request(
            'set_pou_code',
            {'pouPath': POU_PATH, 'expectedHash': self.expected_hash(pou)},
            engine=engine)
        self.assert_failed(result, 'BAD_REQUEST')
        self.assertEqual(project.save_calls, 0)

    def test_stale_hash_is_rejected_without_any_write(self):
        engine, project, _app, pou = self.engine()
        stale = 'f' * 64
        result = self.run_request(
            'set_pou_code',
            {'pouPath': POU_PATH, 'implementation': u'x := 2;', 'expectedHash': stale},
            engine=engine)
        self.assert_failed(result, 'STALE_WRITE')
        self.assertEqual(result['data']['expectedHash'], stale)
        self.assertEqual(result['data']['currentHash'], self.expected_hash(pou))
        self.assertEqual(pou.textual_implementation.replace_calls, [])
        self.assertEqual(project.save_calls, 0)

    def test_write_reads_back_and_saves(self):
        engine, project, _app, pou = self.engine()
        previous = self.expected_hash(pou)
        result = self.run_request(
            'set_pou_code',
            {'pouPath': POU_PATH, 'implementation': u'x := 2;\n',
             'expectedHash': previous},
            engine=engine)
        self.assertTrue(result['success'], result)
        data = result['data']
        self.assertEqual(data['previousHash'], previous)
        self.assertEqual(pou.textual_implementation.text, u'x := 2;\n')
        self.assertEqual(data['hash'],
                         driver.code_hash(pou.textual_declaration.text,
                                          pou.textual_implementation.text))
        self.assertNotEqual(data['hash'], previous)
        self.assertTrue(data['readbackVerified'])
        self.assertTrue(data['saved'])
        self.assertTrue(data['implementationUpdated'])
        self.assertFalse(data['declarationUpdated'])
        self.assertEqual(project.save_calls, 1)

    def test_crlf_readback_difference_is_tolerated(self):
        engine, _project, _app, pou = self.engine()
        previous = self.expected_hash(pou)
        pou.textual_implementation.ignore_replace = True
        original = pou.textual_implementation.text
        result = self.run_request(
            'set_pou_code',
            {'pouPath': POU_PATH, 'implementation': original.replace(u'\n', u'\r\n'),
             'expectedHash': previous},
            engine=engine)
        # The IDE kept the LF text; only newline style differs, so it must pass.
        self.assertTrue(result['success'], result)

    def test_readback_mismatch_rolls_back(self):
        engine, project, _app, pou = self.engine()
        previous = self.expected_hash(pou)
        pou.textual_implementation.ignore_replace = True
        result = self.run_request(
            'set_pou_code',
            {'pouPath': POU_PATH, 'implementation': u'x := 999;\n',
             'expectedHash': previous},
            engine=engine)
        self.assert_failed(result, 'WRITE_FAILED_ROLLED_BACK')
        self.assertTrue(result['data']['restored'])
        self.assertEqual(result['data']['rollbackErrors'], [])
        self.assertEqual(result['data']['hashAfterRollback'], previous)
        self.assertEqual(pou.textual_implementation.text,
                         u'x := 1;\n')
        # The write path never reached project.save(); only the rollback save ran.
        self.assertEqual(project.save_calls, 1)

    def test_save_failure_rolls_back(self):
        engine, project, _app, pou = self.engine()
        previous = self.expected_hash(pou)
        project.save_error_once = RuntimeError('disk full')
        result = self.run_request(
            'set_pou_code',
            {'pouPath': POU_PATH, 'implementation': u'x := 3;\n',
             'expectedHash': previous},
            engine=engine)
        self.assert_failed(result, 'WRITE_FAILED_ROLLED_BACK')
        self.assertTrue(result['data']['restored'])
        self.assertTrue(result['data']['rollbackSaved'])
        self.assertEqual(result['data']['hashAfterRollback'], previous)
        self.assertEqual(pou.textual_implementation.text, u'x := 1;\n')
        self.assertEqual(project.save_calls, 2)

    def test_incomplete_rollback_is_reported_as_incomplete(self):
        engine, project, _app, pou = self.engine()
        previous = self.expected_hash(pou)
        # Declaration write succeeds; implementation write fails; the rollback
        # of the declaration then also fails, so restoration is not provable.
        pou.textual_declaration.fail_after = 1
        pou.textual_implementation.fail_on_replace = True
        result = self.run_request(
            'set_pou_code',
            {'pouPath': POU_PATH, 'declaration': u'PROGRAM PLC_PRG\nVAR\nx : INT;\nEND_VAR\n',
             'implementation': u'x := 4;\n', 'expectedHash': previous},
            engine=engine)
        self.assert_failed(result, 'WRITE_FAILED_ROLLBACK_INCOMPLETE')
        self.assertFalse(result['data']['restored'])
        self.assertTrue(result['data']['rollbackErrors'])

    def test_unsupported_section_is_rejected_before_any_write(self):
        engine, project, _app, pou = self.engine()
        previous = self.expected_hash(pou)
        # Same text, so the hash gate passes, but the part cannot be replaced.
        pou.textual_declaration = ReadOnlyPart(pou.textual_declaration.text)
        result = self.run_request(
            'set_pou_code',
            {'pouPath': POU_PATH, 'declaration': u'PROGRAM X\nEND_VAR\n',
             'expectedHash': previous},
            engine=engine)
        self.assert_failed(result, 'UNSUPPORTED_API')
        self.assertEqual(project.save_calls, 0)


class CompileTests(DriverTestCase):
    def test_error_diagnostics_fail_the_operation(self):
        engine, project, app, _pou = self.build_compile_engine([
            support.FakeMessage(engine_error(), 'C0032: type mismatch',
                                object_name='PLC_PRG', line_number=3,
                                prefix='C', number='0032'),
        ])
        result = self.run_request('compile', engine=engine)
        self.assert_failed(result, 'COMPILE_FAILED')
        data = result['data']
        self.assertTrue(data['completionObserved'])
        self.assertTrue(data['diagnosticsComplete'])
        self.assertEqual(data['errorCount'], 1)
        self.assertEqual(data['warningCount'], 0)
        self.assertEqual(len(data['diagnostics']), 1)
        diagnostic = data['diagnostics'][0]
        self.assertEqual(diagnostic['severity'], 'error')
        self.assertEqual(diagnostic['message'], 'C0032: type mismatch')
        self.assertEqual(diagnostic['file'], 'PLC_PRG')
        self.assertEqual(diagnostic['line'], 3)
        self.assertIn('C0032', diagnostic['rawDiagnostic'])
        self.assertFalse(data['nativeCompiled'])
        self.assertTrue(data['nativeCompiledReason'])
        self.assertEqual(app.build_calls, 1)
        self.assertEqual(app.generate_calls, 1)
        self.assertEqual(app.clean_calls, 2)

    def test_fatal_diagnostic_fails_the_operation(self):
        engine, _project, _app, _pou = self.build_compile_engine([
            support.FakeMessage(engine_fatal(), 'fatal compiler crash'),
        ])
        result = self.run_request('compile', engine=engine)
        self.assert_failed(result, 'COMPILE_FAILED')
        self.assertEqual(result['data']['diagnostics'][0]['severity'], 'fatal')
        self.assertEqual(result['data']['errorCount'], 1)

    def test_warning_only_compile_succeeds(self):
        engine, _project, _app, _pou = self.build_compile_engine([
            support.FakeMessage(engine_warning(), 'unused variable'),
        ])
        result = self.run_request('compile', engine=engine)
        self.assertTrue(result['success'], result)
        self.assertEqual(result['data']['errorCount'], 0)
        self.assertEqual(result['data']['warningCount'], 1)
        self.assertTrue(result['data']['diagnosticsComplete'])
        self.assertFalse(result['nativeCompiled'])

    def test_info_and_text_messages_are_not_diagnostics(self):
        engine, _project, _app, _pou = self.build_compile_engine([
            support.FakeMessage(engine_info(), 'build started'),
            support.FakeMessage(engine_text(), 'plain text'),
        ])
        result = self.run_request('compile', engine=engine)
        self.assertTrue(result['success'], result)
        self.assertEqual(result['data']['diagnostics'], [])
        self.assertEqual(result['data']['totalMessagesObserved'], 2)

    def test_unreadable_category_fails_closed(self):
        engine, _project, _app, _pou = self.build_compile_engine([])
        engine.system.none_categories = set([BUILD_GUID])
        result = self.run_request('compile', engine=engine)
        self.assert_failed(result, 'COMPILE_DIAGNOSTICS_INCOMPLETE')
        self.assertFalse(result['data']['diagnosticsComplete'])
        self.assertFalse(result['data']['completionObserved'])
        self.assertTrue(result['data']['collectionErrors'])

    def test_missing_build_category_fails_closed(self):
        engine, _project, _app, _pou = self.build_compile_engine(
            [], categories=[support.FakeGuid(PRECOMPILE_GUID)])
        result = self.run_request('compile', engine=engine)
        self.assert_failed(result, 'COMPILE_DIAGNOSTICS_INCOMPLETE')
        self.assertFalse(result['data']['completionObserved'])

    def test_unknown_severity_fails_closed(self):
        engine, _project, _app, _pou = self.build_compile_engine([])
        engine.system.messages[BUILD_GUID] = [
            support.FakeMessage(engine.Severity.unclassified(), 'mystery'),
        ]
        result = self.run_request('compile', engine=engine)
        self.assert_failed(result, 'COMPILE_DIAGNOSTICS_INCOMPLETE')
        self.assertEqual(result['data']['severityHistogram'].get('unknown'), 1)

    def test_missing_clear_messages_fails_closed(self):
        engine, _project, _app, _pou = self.build_compile_engine([])
        engine.system.clear_messages = None
        result = self.run_request('compile', engine=engine)
        self.assert_failed(result, 'COMPILE_DIAGNOSTICS_INCOMPLETE')

    def test_multiple_applications_are_not_guessed(self):
        engine, _project, _app, _pou = self.engine(
            extra_applications=[support.FakeApplication('SecondApp')],
            active_application=False)
        engine.system.categories = [support.FakeGuid(BUILD_GUID)]
        result = self.run_request('compile', engine=engine)
        self.assert_failed(result, 'COMPILE_TARGET_AMBIGUOUS')
        self.assertEqual(result['data']['applications'], ['SecondApp', 'Application'])

    def test_single_application_without_active_is_used_with_a_warning(self):
        engine, _project, _app, _pou = self.engine(active_application=False)
        engine.system.categories = [support.FakeGuid(BUILD_GUID)]
        result = self.run_request('compile', engine=engine)
        self.assertTrue(result['success'], result)
        self.assertTrue(any('only application node' in item
                            for item in result['data']['warnings']))

    def test_fallback_category_enumeration_still_requires_build_category(self):
        engine, _project, _app, _pou = self.build_compile_engine([])
        engine.system.enumerate_error = RuntimeError('enumeration failed')
        result = self.run_request('compile', engine=engine)
        self.assertTrue(result['success'], result)
        data = result['data']
        self.assertEqual(data['categorySource'], 'fallback')
        self.assertEqual(len(engine.system.clear_calls), 3)
        self.assertTrue(data['completionObserved'])

    def test_missing_compile_entry_point_is_unsupported(self):
        engine, _project, app, _pou = self.engine()
        engine.system.categories = [support.FakeGuid(BUILD_GUID)]
        app.build = None
        app.generate_code = None
        result = self.run_request('compile', engine=engine)
        self.assert_failed(result, 'UNSUPPORTED_API')

    def test_compile_rejects_arguments(self):
        engine, _project, _app, _pou = self.engine()
        result = self.run_request('compile', {'target': 'Application'}, engine=engine)
        self.assert_failed(result, 'BAD_REQUEST')

    def test_compile_writes_evidence_artifact_next_to_result(self):
        engine, _project, _app, _pou = self.build_compile_engine([
            support.FakeMessage(engine_warning(), 'unused variable'),
        ])
        request_path = os.path.join(self.root, 'request.json')
        result_path = os.path.join(self.root, 'result.json')
        write_json(request_path, self.request('compile'))
        code = driver.main(request_path=request_path, result_path=result_path, engine=engine)
        self.assertEqual(code, 0)
        parsed = read_json(result_path)
        artifacts = parsed['data']['artifacts']
        self.assertEqual(len(artifacts), 1)
        artifact_path = os.path.join(self.root, artifacts[0]['relativePath'])
        self.assertTrue(os.path.isfile(artifact_path))
        raw = read_bytes(artifact_path)
        self.assertEqual(artifacts[0]['length'], len(raw))
        self.assertEqual(artifacts[0]['sha256'], hashlib.sha256(raw).hexdigest())
        evidence = json.loads(raw.decode('utf-8'))
        self.assertEqual(evidence['operation'], 'compile')
        self.assertEqual(len(evidence['diagnostics']), 1)


class ExportTests(DriverTestCase):
    def test_export_writes_archive_and_reports_hash(self):
        engine, project, _app, _pou = self.engine()
        output = os.path.join(self.root, 'out', 'Demo.projectarchive')
        result = self.run_request('export', {'outputPath': output}, engine=engine)
        self.assertTrue(result['success'], result)
        data = result['data']
        self.assertEqual(data['outputPath'], output)
        self.assertEqual(data['method'], 'save_archive')
        self.assertEqual(data['length'], len(project.archive_bytes))
        self.assertEqual(data['sha256'], hashlib.sha256(project.archive_bytes).hexdigest())
        self.assertEqual(len(data['artifacts']), 1)
        self.assertTrue(os.path.isfile(output))

    def test_export_rejects_output_outside_working_copy(self):
        engine, _project, _app, _pou = self.engine()
        outside = os.path.join(tempfile.gettempdir(), 'plcmcp-escape.projectarchive')
        result = self.run_request('export', {'outputPath': outside}, engine=engine)
        self.assert_failed(result, 'EXPORT_PATH_REJECTED')

    def test_export_rejects_relative_escape(self):
        engine, _project, _app, _pou = self.engine()
        sneaky = os.path.join(self.root, '..', 'escaped.projectarchive')
        result = self.run_request('export', {'outputPath': sneaky}, engine=engine)
        self.assert_failed(result, 'EXPORT_PATH_REJECTED')

    def test_export_rejects_existing_output(self):
        engine, _project, _app, _pou = self.engine()
        output = os.path.join(self.root, 'existing.projectarchive')
        support.write_project_file(output, b'already here')
        result = self.run_request('export', {'outputPath': output}, engine=engine)
        self.assert_failed(result, 'EXPORT_PATH_REJECTED')

    def test_export_rejects_the_project_file_itself(self):
        engine, _project, _app, _pou = self.engine()
        result = self.run_request('export', {'outputPath': self.project_path}, engine=engine)
        self.assert_failed(result, 'EXPORT_PATH_REJECTED')

    def test_export_without_archive_api_is_unsupported(self):
        engine, project, _app, _pou = self.engine()
        project.save_archive = None
        output = os.path.join(self.root, 'archive.projectarchive')
        result = self.run_request('export', {'outputPath': output}, engine=engine)
        self.assert_failed(result, 'UNSUPPORTED_API')

    def test_export_fails_when_archive_is_not_written(self):
        engine, project, _app, _pou = self.engine()
        project.archive_writes_nothing = True
        output = os.path.join(self.root, 'archive.projectarchive')
        result = self.run_request('export', {'outputPath': output}, engine=engine)
        self.assert_failed(result, 'EXPORT_FAILED')

    def test_export_requires_output_path(self):
        engine, _project, _app, _pou = self.engine()
        result = self.run_request('export', {}, engine=engine)
        self.assert_failed(result, 'BAD_REQUEST')


class MainEntryPointTests(DriverTestCase):
    def test_main_writes_utf8_result_atomically(self):
        engine, _project, _app, _pou = self.engine(
            implementation=u'x := 1; (* \u4e2d\u6587\u6ce8\u91ca *)\n')
        request_path = os.path.join(self.root, 'request.json')
        result_path = os.path.join(self.root, 'result.json')
        write_json(request_path, self.request('read_pou', {'pouPath': POU_PATH}))
        code = driver.main(request_path=request_path, result_path=result_path, engine=engine)
        self.assertEqual(code, 0)
        self.assertTrue(os.path.isfile(result_path))
        self.assertFalse(os.path.exists(result_path + driver.TEMP_SUFFIX))
        raw = read_bytes(result_path)
        self.assertFalse(raw.startswith(b'\xef\xbb\xbf'))
        parsed = json.loads(raw.decode('utf-8'))
        self.assertTrue(parsed['success'], parsed)
        self.assertIn(u'\u4e2d\u6587', parsed['data']['implementation'])

    def test_main_reports_bad_request_for_unreadable_request_file(self):
        engine, _project, _app, _pou = self.engine()
        request_path = os.path.join(self.root, 'request.json')
        result_path = os.path.join(self.root, 'result.json')
        handle = io.open(request_path, 'wb')
        try:
            handle.write(b'{not json')
        finally:
            handle.close()
        code = driver.main(request_path=request_path, result_path=result_path, engine=engine)
        self.assertEqual(code, 1)
        parsed = read_json(result_path)
        self.assertFalse(parsed['success'])
        self.assertEqual(parsed['code'], 'BAD_REQUEST')

    def test_main_returns_2_when_result_path_is_unknown(self):
        previous = os.environ.pop(driver.RESULT_ENV_VAR, None)
        try:
            self.assertEqual(driver.main(request_path=None, result_path=None), 2)
        finally:
            if previous is not None:
                os.environ[driver.RESULT_ENV_VAR] = previous

    def test_main_reports_unhandled_errors_as_internal_error(self):
        engine, _project, _app, _pou = self.engine()
        request_path = os.path.join(self.root, 'request.json')
        result_path = os.path.join(self.root, 'result.json')
        write_json(request_path, self.request('read_pou', {'pouPath': POU_PATH}))

        def boom(_context):
            raise RuntimeError('unexpected driver fault')

        original = driver.OPERATION_HANDLERS['read_pou']
        driver.OPERATION_HANDLERS['read_pou'] = boom
        try:
            code = driver.main(request_path=request_path, result_path=result_path,
                               engine=engine)
        finally:
            driver.OPERATION_HANDLERS['read_pou'] = original
        self.assertEqual(code, 1)
        parsed = read_json(result_path)
        self.assertEqual(parsed['code'], 'INTERNAL_ERROR')
        self.assertIn('traceback', parsed['data'])


class SourceGuardTests(unittest.TestCase):
    """Static guards: Python 2.7 compatibility and 'no arbitrary eval'."""

    @classmethod
    def setUpClass(cls):
        cls.source = read_bytes(os.path.join(PACKAGE_ROOT, 'offline_driver.py')).decode('utf-8')

    def assert_absent(self, pattern, why):
        hits = [match.start() for match in re.finditer(pattern, self.source)]
        self.assertEqual(hits, [], '%s found at %r' % (why, hits[:3]))

    def test_no_python3_only_syntax(self):
        self.assert_absent(r'(?<![\w.])f["\']', 'f-string')
        self.assert_absent(r':=', 'walrus operator')
        self.assert_absent(r'\bnonlocal\b', 'nonlocal')
        self.assert_absent(r'yield\s+from', 'yield from')
        self.assert_absent(r'\basync\s+(def|with)\b', 'async syntax')
        self.assert_absent(r'exist_ok', 'os.makedirs(exist_ok=...)')
        self.assert_absent(r'def\s+\w+\s*\([^)]*:\s*\w+\s*[,)]', 'argument annotation')

    def test_no_arbitrary_eval_or_exec(self):
        self.assert_absent(r'\beval\s*\(', 'eval call')
        self.assert_absent(r'\bexec\s*\(', 'exec call')
        self.assert_absent(r'__import__', 'dynamic import')

    def test_only_standard_library_top_level_imports(self):
        imports = set()
        for line in self.source.splitlines():
            match = re.match(r'import\s+([\w.]+)', line)
            if match:
                imports.add(match.group(1))
        self.assertEqual(imports, set(['hashlib', 'json', 'os', 'sys', 'traceback']))

    def test_no_online_or_download_operation_is_exposed(self):
        for forbidden in ('ensure_online_connection', 'download_to_device',
                          'start_stop_application', 'set_simulation_mode',
                          'attach_session'):
            self.assertNotIn('OPERATION_' + forbidden.upper(), self.source)
        self.assertEqual(
            tuple(sorted(driver.SUPPORTED_OPERATIONS)),
            ('compile', 'export', 'inspect', 'read_pou', 'set_pou_code'))


# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------

class ReadOnlyPart(object):
    """A textual part that exposes ``text`` but no ``replace``."""

    def __init__(self, text):
        self.text = text


def read_bytes(path):
    handle = io.open(path, 'rb')
    try:
        return handle.read()
    finally:
        handle.close()


def engine_error():
    return support.FakeSeverityValue('Error')


def engine_fatal():
    return support.FakeSeverityValue('FatalError')


def engine_warning():
    return support.FakeSeverityValue('Warning')


def engine_info():
    return support.FakeSeverityValue('Information')


def engine_text():
    return support.FakeSeverityValue('Text')


def write_json(path, payload):
    handle = io.open(path, 'wb')
    try:
        handle.write(json.dumps(payload, ensure_ascii=False).encode('utf-8'))
    finally:
        handle.close()


def read_json(path):
    handle = io.open(path, 'rb')
    try:
        raw = handle.read()
    finally:
        handle.close()
    return json.loads(raw.decode('utf-8'))


if __name__ == '__main__':
    unittest.main()
