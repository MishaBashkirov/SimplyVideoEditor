Папка для нативных библиотек FFmpeg
==================================

VideoDecoderService ищет нативные DLL здесь:
    <папка приложения>\ffmpeg

Скопируйте сюда 64-битные (x64) shared-сборки FFmpeg версии 9.0.x
(например, с https://www.gyan.dev/ffmpeg/builds/ — "shared" или "full-shared").
Нужны как минимум:

    avutil-*.dll
    avcodec-*.dll
    avformat-*.dll
    swscale-*.dll

а также все их зависимости из той же папки bin (avdevice, avfilter, swresample и т.д.).
При сборке проекта файлы отсюда автоматически копируются в выходную папку.

Важно: разрядность DLL должна совпадать с разрядностью приложения (x64).
