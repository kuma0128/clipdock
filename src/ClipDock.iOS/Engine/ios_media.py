"""iPhone entry point. The player scripts run in the system JavaScriptCore framework."""
import ctypes

import _clipdock_js
from yt_dlp.downloader import fragment
from yt_dlp.extractor.youtube.jsc._builtin.ejs import EJSBaseJCP
from yt_dlp.extractor.youtube.jsc.provider import JsChallengeProviderError, register_provider

import media


@register_provider
class AppleJavaScriptCoreJCP(EJSBaseJCP):
    JS_RUNTIME_NAME = 'JavaScriptCore'

    def is_available(self):
        return self._available

    def _run_js_runtime(self, script):
        try:
            return _clipdock_js.evaluate(script)
        except ValueError as exc:
            raise JsChallengeProviderError(str(exc)) from exc


_crypt = ctypes.CDLL(None).CCCrypt
_crypt.argtypes = [ctypes.c_uint32] * 3 + [
    ctypes.c_char_p, ctypes.c_size_t, ctypes.c_char_p, ctypes.c_char_p, ctypes.c_size_t,
    ctypes.c_void_p, ctypes.c_size_t, ctypes.POINTER(ctypes.c_size_t)]


def decrypt(data, key, iv):
    """AES-CBC by the system. In Python alone it takes seconds for each megabyte of an encrypted stream."""
    result, size = ctypes.create_string_buffer(len(data)), ctypes.c_size_t()
    if _crypt(1, 0, 0, key, len(key), iv, data, len(data), result, len(data), ctypes.byref(size)):
        raise OSError("Cannot decrypt")
    return result.raw[:size.value]


fragment.aes_cbc_decrypt_bytes = decrypt


def run(link, directory, progress):
    return media.run(link, directory, progress, segmented=True)
