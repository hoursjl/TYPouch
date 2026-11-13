import ctypes as C

from pathlib import Path
import struct
import threading


def varint(number):
    result = bytearray()
    while number > 127:
        result.append((number & 127) | 128)
        number >>= 7
    return bytes(result + bytes([number]))


def scalar(field, value):
    return varint(field << 3) + varint(value)


def blob(field, value):
    return varint((field << 3) | 2) + varint(len(value)) + value


def fields(data):
    offset = 0
    def integer():
        nonlocal offset
        result = 0
        for shift in range(0, 70, 7):
            if offset >= len(data):
                raise ValueError('Truncated protobuf')
            value = data[offset]
            offset += 1
            result |= (value & 127) << shift
            if value < 128:
                return result
        raise ValueError('Invalid protobuf integer')
    result = {}
    while offset < len(data):
        tag = integer()
        number, wire = tag >> 3, tag & 7
        if not number:
            raise ValueError('Invalid protobuf field')
        if wire == 0:
            value = integer()
        elif wire in (1, 2, 5):
            size = integer() if wire == 2 else 8 if wire == 1 else 4
            if size > len(data) - offset:
                raise ValueError('Invalid protobuf size')
            value = data[offset:offset + size]
            offset += size
        else:
            raise ValueError('Unsupported protobuf wire')
        result.setdefault(number, []).append(value)
    return result


def recognize(image_path, plugin, runtime, host, log_root):
    module = C.CDLL(str(runtime / 'mmmojo_64.dll'))
    def function(name, result, arguments):
        call = getattr(module, name)
        call.restype = result
        call.argtypes = arguments
        return call
    pointer, integer = C.c_void_p, C.c_uint32
    initialize = function('InitializeMMMojo', None, [C.c_int, pointer])
    shutdown = function('ShutdownMMMojo', None, [])
    create = function('CreateMMMojoEnvironment', pointer, [])
    callbacks = function('SetMMMojoEnvironmentCallbacks', None, [pointer, C.c_int])
    parameters = function('SetMMMojoEnvironmentInitParams', None, [pointer, C.c_int])
    switch = function('AppendMMSubProcessSwitchNative', None, [pointer, C.c_char_p, C.c_wchar_p])
    start = function('StartMMMojoEnvironment', None, [pointer])
    stop = function('StopMMMojoEnvironment', None, [pointer])
    remove = function('RemoveMMMojoEnvironment', None, [pointer])
    read = function('GetMMMojoReadInfoRequest', pointer, [pointer, C.POINTER(integer)])
    release = function('RemoveMMMojoReadInfo', None, [pointer])
    write = function('CreateMMMojoWriteInfo', pointer, [C.c_int, C.c_bool, integer])
    payload = function('GetMMMojoWriteInfoRequest', pointer, [pointer, C.c_size_t])
    send = function('SendMMMojoWriteInfo', C.c_bool, [pointer, pointer])
    remove_write = function('RemoveMMMojoWriteInfo', None, [pointer])
    ready, done = threading.Event(), threading.Event()
    state = {'supported': False, 'response': None, 'error': None}
    @C.CFUNCTYPE(None, integer, pointer, pointer)
    def pushed(request, info, _):
        try:
            count = integer()
            address = read(info, C.byref(count))
            if count.value > 2 * 1024 * 1024 or (count.value and not address):
                raise ValueError('Oversized response')
            message = fields(C.string_at(address, count.value))
            if request == 10001:
                state['supported'] = message.get(1, [0])[0] == 1
                ready.set()
            elif request == 10011 and message.get(1, [0])[0] == 2:
                state['response'] = message
                done.set()
        except Exception:
            state['error'] = 'response'
            ready.set()
            done.set()
        finally:
            release(info)
    @C.CFUNCTYPE(None, C.c_int, pointer)
    def failed(_, __):
        state['error'] = 'initialization'
        ready.set()
        done.set()
    initialize(0, None)
    environment = create()
    if not environment:
        shutdown()
        raise RuntimeError('initialization')
    try:
        callbacks(environment, 0, C.c_void_p())
        callbacks(environment, 1, pushed)
        callbacks(environment, 2, pushed)
        callbacks(environment, 3, pushed)
        connect_callback = C.CFUNCTYPE(None, C.c_bool, pointer)(lambda *_: None)
        notify_callback = C.CFUNCTYPE(None, pointer)(lambda *_: None)
        error_callback = C.CFUNCTYPE(None, pointer, C.c_int, pointer)(lambda *_: None)
        callbacks(environment, 4, connect_callback)
        callbacks(environment, 5, notify_callback)
        callbacks(environment, 6, notify_callback)
        callbacks(environment, 8, error_callback)
        callbacks(environment, 7, failed)
        parameters(environment, 0, C.c_bool(True))
        parameters(environment, 2, C.c_wchar_p(str(host)))
        parameters(environment, 3, C.c_wchar_p(str(log_root / 'mojo.log')))
        parameters(environment, 4, C.c_bool(False))
        switch(environment, b'no-sandbox', '')
        switch(environment, b'type', 'wxocr')
        switch(environment, b'app-path', str(plugin.parent))
        switch(environment, b'user-lib-dir', str(runtime))
        start(environment)
        if not ready.wait(8) or not state['supported'] or state['error']:
            raise RuntimeError('initialization')
        request = scalar(1, 2) + blob(2, str(image_path).encode('utf-8')) + blob(6, scalar(1, 1) + scalar(2, 1) + scalar(3, 0))
        info = write(1, False, 10010)
        if not info:
            raise RuntimeError('request')
        address = payload(info, len(request))
        if not address:
            remove_write(info)
            raise RuntimeError('request')
        C.memmove(address, request, len(request))
        if not send(environment, info):
            raise RuntimeError('request')
        if not done.wait(12) or state['error']:
            raise RuntimeError('timeout')
        response = state['response']
        if response.get(2, [0])[0] != 0:
            raise RuntimeError('recognition')
        result = []
        for item in fields(response.get(3, [b''])[0]).get(3, []):
            line = fields(item)
            value = lambda number: struct.unpack('<f', line.get(number, [b'\0' * 4])[0])[0]
            left, top, right, bottom = [value(n) for n in range(5, 9)]
            result.append(([[left, top], [right, top], [right, bottom], [left, bottom]], line.get(2, [b''])[0].decode('utf-8'), value(3)))
        return result
    finally:
        stop(environment)
        remove(environment)
        shutdown()



