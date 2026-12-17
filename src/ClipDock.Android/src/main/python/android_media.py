"""Android entry point. Encrypted streams are decrypted by the system."""
from java import jclass
from yt_dlp.downloader import fragment

import media

Cipher = jclass("javax.crypto.Cipher")
Key = jclass("javax.crypto.spec.SecretKeySpec")
Start = jclass("javax.crypto.spec.IvParameterSpec")


def decrypt(data, key, iv):
    """AES-CBC. In Python alone it takes seconds for each megabyte."""
    cipher = Cipher.getInstance("AES/CBC/NoPadding")
    cipher.init(Cipher.DECRYPT_MODE, Key(key, "AES"), Start(iv))
    return bytes(cipher.doFinal(data))


fragment.aes_cbc_decrypt_bytes = decrypt


def run(link, directory, progress):
    return media.run(link, directory, progress)
