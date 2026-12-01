# -*- coding: utf-8 -*-
"""Minimal fakes for the InoProShop offline driver's ``scriptengine`` surface.

These are mocks for offline unit testing only. They model the object shapes the
driver touches (projects / objects / textual parts / message categories) and
nothing else; they are NOT a simulator of InoProShop and prove nothing about the
real IDE API.
"""

import os


class FakeGuid(object):
    def __init__(self, text):
        self.text = text

    def __str__(self):
        return self.text

    def __repr__(self):
        return 'FakeGuid(%r)' % self.text

    def __eq__(self, other):
        return str(self) == str(other)

    def __ne__(self, other):
        return not self.__eq__(other)

    def __hash__(self):
        return hash(str(self))


class FakeGuidFactory(object):
    def __call__(self, text):
        return FakeGuid(text)


class FakeSeverityValue(object):
    def __init__(self, name):
        self.name = name

    def __str__(self):
        return self.name

    def __repr__(self):
        return 'FakeSeverityValue(%r)' % self.name


class FakeSeverity(object):
    def __init__(self):
        self.FatalError = FakeSeverityValue('FatalError')
        self.Error = FakeSeverityValue('Error')
        self.Warning = FakeSeverityValue('Warning')
        self.Information = FakeSeverityValue('Information')
        self.Text = FakeSeverityValue('Text')

    def unclassified(self):
        """A severity value the driver must refuse to classify."""
        return FakeSeverityValue('UnclassifiedThing')


class FakeVersionUpdateFlags(object):
    NoUpdates = 1
    SilentMode = 2


class FakeMessage(object):
    def __init__(self, severity, text, object_name=None, line_number=None,
                 position_text=None, prefix=None, number=None):
        self.severity = severity
        self.text = text
        self.object_name = object_name
        self.line_number = line_number
        self.position_text = position_text
        self.prefix = prefix
        self.number = number


class FakeSystem(object):
    def __init__(self):
        self.categories = []
        self.messages = {}
        self.descriptions = {}
        self.none_categories = set()
        self.enumerate_error = None
        self.clear_error = None
        self.clear_calls = []
        self.collect_calls = []

    def get_message_categories(self):
        if self.enumerate_error is not None:
            raise self.enumerate_error
        return list(self.categories)

    def get_message_category_description(self, guid):
        return self.descriptions.get(str(guid), str(guid))

    def clear_messages(self, guid):
        self.clear_calls.append(str(guid))
        if self.clear_error is not None:
            raise self.clear_error

    def get_message_objects(self, guid):
        key = str(guid)
        self.collect_calls.append(key)
        if key in self.none_categories:
            return None
        return self.messages.get(key, [])


class FakePart(object):
    """Textual declaration/implementation part with a ``replace`` method."""

    def __init__(self, text, fail_on_replace=False, ignore_replace=False,
                 fail_after=None):
        self._text = text
        self.replace_calls = []
        self.fail_on_replace = fail_on_replace
        self.ignore_replace = ignore_replace
        self.fail_after = fail_after

    @property
    def text(self):
        return self._text

    def replace(self, new_text):
        self.replace_calls.append(new_text)
        if self.fail_after is not None and len(self.replace_calls) > self.fail_after:
            raise RuntimeError('replace rejected by fake after %d call(s)' % self.fail_after)
        if self.fail_on_replace:
            raise RuntimeError('replace rejected by fake')
        if not self.ignore_replace:
            self._text = new_text


class FakeObject(object):
    def __init__(self, name, is_application=False, is_folder=False, is_pou=False):
        self._name = name
        self._children = []
        self.is_application = is_application
        self.is_folder = is_folder
        self.is_pou = is_pou

    def get_name(self):
        return self._name

    def get_children(self, recursive=False):
        if not recursive:
            return list(self._children)
        collected = []
        for child in self._children:
            collected.append(child)
            if hasattr(child, 'get_children'):
                collected.extend(child.get_children(True))
        return collected

    def add(self, child):
        self._children.append(child)
        return child


class FakePou(FakeObject):
    def __init__(self, name, declaration=u'', implementation=u'',
                 fail_on_replace=False, ignore_replace=False):
        FakeObject.__init__(self, name, is_pou=True)
        self.textual_declaration = FakePart(declaration,
                                            fail_on_replace=fail_on_replace,
                                            ignore_replace=ignore_replace)
        self.textual_implementation = FakePart(implementation,
                                               fail_on_replace=fail_on_replace,
                                               ignore_replace=ignore_replace)


class FakeApplication(FakeObject):
    def __init__(self, name='Application'):
        FakeObject.__init__(self, name, is_application=True)
        self.build_calls = 0
        self.generate_calls = 0
        self.clean_calls = 0
        self.build_error = None
        self.generate_error = None

    def clean(self):
        self.clean_calls += 1

    def clean_all(self):
        self.clean_calls += 1

    def build(self):
        self.build_calls += 1
        if self.build_error is not None:
            raise self.build_error

    def generate_code(self):
        self.generate_calls += 1
        if self.generate_error is not None:
            raise self.generate_error


class FakeProject(FakeObject):
    def __init__(self, path, name='DemoProject'):
        FakeObject.__init__(self, name)
        self.path = path
        self.dirty = False
        self.save_calls = 0
        self.save_error = None
        self.save_error_once = None
        self.active_application = None
        self.archive_bytes = b'FAKE-ARCHIVE-BYTES'
        self.archive_calls = []
        self.archive_error = None
        self.archive_writes_nothing = False

    def save(self):
        self.save_calls += 1
        if self.save_error is not None:
            raise self.save_error
        if self.save_error_once is not None:
            error = self.save_error_once
            self.save_error_once = None
            raise error
        self.dirty = False

    def save_archive(self, path, comment=None):
        self.archive_calls.append((path, comment))
        if self.archive_error is not None:
            raise self.archive_error
        if self.archive_writes_nothing:
            return
        handle = open(path, 'wb')
        try:
            handle.write(self.archive_bytes)
        finally:
            handle.close()


class FakeProjects(object):
    def __init__(self):
        self.primary = None
        self.open_calls = []
        self.open_result = None
        self.open_error = None

    def open(self, path, update_flags=None):
        self.open_calls.append((path, update_flags))
        if self.open_error is not None:
            raise self.open_error
        if self.open_result is not None:
            self.primary = self.open_result
        return self.open_result


class FakeEngine(object):
    """Stand-in for the ``scriptengine`` module object."""

    __name__ = 'scriptengine'

    def __init__(self):
        self.projects = FakeProjects()
        self.system = FakeSystem()
        self.Severity = FakeSeverity()
        self.VersionUpdateFlags = FakeVersionUpdateFlags()
        self.Guid = FakeGuidFactory()


def build_engine(project_path, extra_applications=None, pou_name='PLC_PRG',
                 declaration=u'PROGRAM PLC_PRG\nVAR\nEND_VAR\n',
                 implementation=u'x := 1;\n',
                 pou_at_root=False,
                 active_application=True):
    """Build a fake engine plus the objects a test usually needs."""
    engine = FakeEngine()
    project = FakeProject(project_path)
    app = FakeApplication('Application')
    pou = FakePou(pou_name, declaration=declaration, implementation=implementation)
    if pou_at_root:
        project.add(pou)
    else:
        app.add(pou)
    for extra in (extra_applications or []):
        project.add(extra)
    project.add(app)
    project.active_application = app if active_application else None
    engine.projects.open_result = project
    return engine, project, app, pou


def write_project_file(project_path, content=b'FAKE-PROJECT-BYTES'):
    directory = os.path.dirname(project_path)
    if directory and not os.path.isdir(directory):
        os.makedirs(directory)
    handle = open(project_path, 'wb')
    try:
        handle.write(content)
    finally:
        handle.close()
