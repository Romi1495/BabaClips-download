using System.Runtime.InteropServices;

namespace BabaClips;

/// <summary>
/// Makes an H.264 copy of an H.265 clip, or a picture of it, or encodes the first frames of a clip anew for
/// <see cref="Mp4Joiner"/>, or mixes a clip's sound tracks into one, with the FFmpeg libraries that come with OBS. It
/// runs in a process of its own, because a driver that crashes takes the whole process with it. See <see cref="Playable"/>.
/// </summary>
/// <remarks>
/// The offsets below are FFmpeg 8's (avcodec 62, avformat 62, avutil 60). They only change with those numbers, which are
/// part of the file names, so another OBS version with other numbers fails to load instead of going wrong.
/// </remarks>
internal static unsafe class Converter
{
    private const string Codec = "avcodec-62", Format = "avformat-62", Util = "avutil-60", Scale = "swscale-9";
    private const int Video = 0, Audio = 1;
    private const int H264 = 27, Mjpeg = 7, Aac = 86018;
    private const int Yuv420 = 0, YuvJpeg = 12, FloatPlanes = 8;
    private const int Skip = 48; // for a stream that isn't even read
    private const int Again = -11, End = -0x20464F45;
    private const int SearchChildren = 1, Write = 2, Backward = 1, Bilinear = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Ratio { public int Num, Den; public readonly double Value => Den == 0 ? 0 : (double)Num / Den; }

    /// <param name="kind">What to make: "video", "picture", "start" or "mix".</param>
    /// <param name="how">"hardware" or "software". For a start: how many frames, the number of the decoder settings and the frame rate, with commas. For a mix, see <see cref="Sound.Describe"/>.</param>
    public static int Run(string kind, string source, string target, string how)
    {
        new Thread(() => { while (Console.In.ReadLine() is not null) { } Environment.Exit(2); }) { IsBackground = true }.Start(); // whoever asked is gone
        try
        {
            av_log_set_level(16); // errors only
            if (kind == "picture") Picture(source, target);
            else if (kind == "mix") Mix(source, target, how);
            else if (kind == "start" && how.Split(',').Select(int.Parse).ToArray() is [var frames, var number, var fps]) Start(source, target, frames, number, fps);
            else Convert(source, target, how == "hardware");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or DllNotFoundException or EntryPointNotFoundException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    // ---- the whole clip ----------------------------------------------------

    private static void Convert(string source, string target, bool hardware)
    {
        nint input = OpenInput(source), file = 0, pb = 0;
        try
        {
            Check(avformat_alloc_output_context2(&file, 0, "mp4", target));
            var output = file;
            var streams = StreamsOf(input);
            var video = Check(av_find_best_stream(input, Video, -1, -1, null, 0));
            var decoder = OpenDecoder(streams[video]);
            var rate = av_guess_frame_rate(input, streams[video], 0);
            // Rounded, because 144.001 at 1440p is just past what level 5.2 allows, and not every decoder takes the next one.
            rate = new Ratio { Num = rate.Value is > 0 and <= 1000 ? Math.Max(1, (int)Math.Round(rate.Value)) : 60, Den = 1 };
            var time = *(Ratio*)(streams[video] + 32);
            var encoder = OpenEncoder(*(nint*)(streams[video] + 16), time, rate, hardware);

            // The picture is made anew. The sound is only copied.
            var place = new int[streams.Length];
            for (var i = 0; i < streams.Length; i++)
            {
                var type = *(int*)*(nint*)(streams[i] + 16);
                place[i] = -1;
                if (i != video && type != Audio) continue;
                var made = avformat_new_stream(output, 0);
                place[i] = *(int*)(made + 8);
                var about = *(nint*)(made + 16);
                if (i == video) Check(avcodec_parameters_from_context(about, encoder));
                else Check(avcodec_parameters_copy(about, *(nint*)(streams[i] + 16)));
                *(int*)(about + 8) = 0; // the tag, which the MP4 writer picks
                *(Ratio*)(made + 32) = *(Ratio*)(streams[i] + 32);
            }
            Check(avio_open(&pb, target, Write));
            *(nint*)(output + 32) = pb;
            nint options = 0;
            Check(av_dict_set(&options, "movflags", "+faststart", 0));
            Check(avformat_write_header(output, &options));
            var written = StreamsOf(output);

            nint packet = av_packet_alloc(), coded = av_packet_alloc(), frame = av_frame_alloc(), scaler = 0;
            var seconds = Math.Max(0.001, *(long*)(streams[video] + 48) * time.Value);
            var last = long.MinValue;
            var said = -1;

            void Encode(nint picture)
            {
                Check(avcodec_send_frame(encoder, picture));
                while (true)
                {
                    var result = avcodec_receive_packet(encoder, coded);
                    if (result is Again or End) return;
                    Check(result);
                    *(int*)(coded + 36) = place[video];
                    *(long*)(coded + 64) = Math.Max(1, (long)Math.Round(1 / rate.Value / time.Value)); // counts for the last one only
                    av_packet_rescale_ts(coded, time, *(Ratio*)(written[place[video]] + 32));
                    Check(av_interleaved_write_frame(output, coded));
                }
            }

            void Decode(nint data)
            {
                if (avcodec_send_packet(decoder, data) is < 0 and not End) return; // a damaged piece. The rest may be fine.
                while (avcodec_receive_frame(decoder, frame) >= 0)
                {
                    var at = *(long*)(frame + 136);
                    if (at > last)
                    {
                        last = at;
                        *(int*)(frame + 120) = 0; // the kind of frame it was, so the encoder makes its own choice
                        if (*(int*)(frame + 116) is Yuv420) Encode(frame);
                        else // 10-bit colour, for example, which H.264 players don't take
                        {
                            var picture = Scaled(frame, *(int*)(frame + 104), *(int*)(frame + 108), Yuv420, ref scaler);
                            *(long*)(picture + 136) = at;
                            Encode(picture);
                            av_frame_free(&picture);
                        }
                        var percent = (int)Math.Clamp(at * time.Value / seconds * 100, 0, 99);
                        if (percent > said) Console.WriteLine(said = percent);
                    }
                    av_frame_unref(frame);
                }
            }

            while (av_read_frame(input, packet) >= 0)
            {
                var from = *(int*)(packet + 36);
                if (from == video) Decode(packet);
                else if (place[from] >= 0)
                {
                    *(int*)(packet + 36) = place[from];
                    av_packet_rescale_ts(packet, *(Ratio*)(streams[from] + 32), *(Ratio*)(written[place[from]] + 32));
                    *(long*)(packet + 72) = -1; // where it was in the old file
                    Check(av_interleaved_write_frame(output, packet));
                }
                av_packet_unref(packet);
            }
            Decode(0);
            if (last == long.MinValue) throw new IOException("No picture could be read.");
            Encode(0);
            Check(av_write_trailer(output));
            Check(avio_closep(&pb));
        }
        finally { if (pb != 0) avio_closep(&pb); } // the process ends here, which frees the rest
    }

    private static nint OpenEncoder(nint source, Ratio time, Ratio rate, bool hardware)
    {
        // The amounts of detail look about the same, and are high enough that you don't see the difference with the clip.
        (string Name, (string, string)[] Options)[] choices =
        [
            ("h264_nvenc", [("preset", "p4"), ("rc", "vbr"), ("cq", "21")]),
            ("h264_amf", [("quality", "balanced"), ("rc", "cqp"), ("qp_i", "20"), ("qp_p", "21")]),
            ("libx264", [("preset", "veryfast"), ("crf", "20")]),
        ];
        foreach (var (name, options) in hardware ? choices : choices[^1..])
        {
            var codec = avcodec_find_encoder_by_name(name);
            if (codec == 0) continue;
            var encoder = NewEncoder(codec, H264, source, Yuv420, *(int*)(source + 72), *(int*)(source + 76), rate);
            Set(encoder, "time_base", $"{time.Num}/{time.Den}");
            Set(encoder, "g", $"{rate.Num}"); // a full picture every second, so jumping around is quick
            Set(encoder, "bf", "0");
            Set(encoder, "b", "0");
            Set(encoder, "flags", "+global_header");
            Set(encoder, "threads", "0");
            foreach (var (option, value) in options) Set(encoder, option, value);
            if (avcodec_open2(encoder, codec, 0) >= 0) return encoder;
            avcodec_free_context(&encoder);
        }
        throw new IOException("No H.264 encoder works.");
    }

    // ---- the first frames of a clip ------------------------------------------

    /// <summary>
    /// The first frames you see, as one piece that needs nothing before or after it. Always on the CPU: it's under a second
    /// of video, and only x264 can give the decoder settings another number. The times in the file mean nothing.
    /// </summary>
    private static void Start(string source, string target, int frames, int number, int fps)
    {
        nint input = OpenInput(source), file = 0, pb = 0;
        try
        {
            var streams = StreamsOf(input);
            var video = Check(av_find_best_stream(input, Video, -1, -1, null, 0));
            var decoder = OpenDecoder(streams[video]);
            var about = *(nint*)(streams[video] + 16);
            var rate = new Ratio { Num = fps, Den = 1 };
            var codec = avcodec_find_encoder_by_name("libx264");
            if (codec == 0) throw new IOException("No H.264 encoder works.");
            var encoder = NewEncoder(codec, H264, about, Yuv420, *(int*)(about + 72), *(int*)(about + 76), rate);
            Set(encoder, "time_base", $"1/{fps}");
            Set(encoder, "g", $"{fps}");
            Set(encoder, "bf", "0"); // each frame is shown right after it's decoded
            Set(encoder, "b", "0");
            Set(encoder, "flags", "+global_header");
            Set(encoder, "threads", "0");
            Set(encoder, "preset", "veryfast");
            Set(encoder, "profile", "high");
            Set(encoder, "crf", "16"); // a little better than the clip, so you can't see where it changes
            Set(encoder, "x264-params", $"sps-id={number}");
            Check(avcodec_open2(encoder, codec, 0));

            Check(avformat_alloc_output_context2(&file, 0, "mp4", target));
            var output = file;
            var made = avformat_new_stream(output, 0);
            Check(avcodec_parameters_from_context(*(nint*)(made + 16), encoder));
            *(Ratio*)(made + 32) = new Ratio { Num = 1, Den = fps };
            Check(avio_open(&pb, target, Write));
            *(nint*)(output + 32) = pb;
            Check(avformat_write_header(output, null));

            nint packet = av_packet_alloc(), coded = av_packet_alloc(), frame = av_frame_alloc(), scaler = 0;
            var done = 0;

            void Encode(nint picture)
            {
                Check(avcodec_send_frame(encoder, picture));
                while (true)
                {
                    var result = avcodec_receive_packet(encoder, coded);
                    if (result is Again or End) return;
                    Check(result);
                    *(int*)(coded + 36) = 0;
                    *(long*)(coded + 64) = 1;
                    av_packet_rescale_ts(coded, new Ratio { Num = 1, Den = fps }, *(Ratio*)(made + 32));
                    Check(av_interleaved_write_frame(output, coded));
                }
            }

            void Decode(nint data)
            {
                if (avcodec_send_packet(decoder, data) is < 0 and not End) return;
                while (done < frames && avcodec_receive_frame(decoder, frame) >= 0)
                {
                    *(int*)(frame + 120) = 0;
                    var picture = *(int*)(frame + 116) is Yuv420 ? frame : Scaled(frame, *(int*)(frame + 104), *(int*)(frame + 108), Yuv420, ref scaler);
                    *(long*)(picture + 136) = done++;
                    Encode(picture);
                    if (picture != frame) av_frame_free(&picture);
                    av_frame_unref(frame);
                }
            }

            while (done < frames && av_read_frame(input, packet) >= 0)
            {
                if (*(int*)(packet + 36) == video) Decode(packet);
                av_packet_unref(packet);
            }
            if (done < frames) Decode(0);
            if (done < frames) throw new IOException("The start of the clip couldn't be read.");
            Encode(0);
            Check(av_write_trailer(output));
            Check(avio_closep(&pb));
        }
        finally { if (pb != 0) avio_closep(&pb); }
    }

    // ---- the sound -----------------------------------------------------------

    /// <summary>
    /// Adds up some of the sound tracks, each at its own level, and writes them as one AAC track that is exactly as long as
    /// the part asked for. The limiter is the one in the page, so it sounds like what you heard there.
    /// </summary>
    private static void Mix(string source, string target, string how)
    {
        const int block = 1024, room = 1 << 20; // the room is about 20 seconds, for tracks that aren't stored close together
        var (start, end, levels) = Sound.Parse(how);
        nint input = OpenInput(source), file = 0, pb = 0;
        try
        {
            var streams = StreamsOf(input);
            var sounds = Enumerable.Range(0, streams.Length).Where(i => *(int*)*(nint*)(streams[i] + 16) == Audio).ToArray();
            if (levels.Keys.Any(n => n >= sounds.Length)) throw new IOException("This clip doesn't have those sounds.");
            var used = levels.Keys.Select(n => sounds[n]).ToArray();
            var gains = levels.Values.ToArray();
            for (var i = 0; i < streams.Length; i++)
                if (!used.Contains(i)) *(int*)(streams[i] + 68) = Skip;

            var rate = *(int*)(*(nint*)(streams[used[0]] + 16) + 152);
            if (rate <= 0 || used.Any(i => *(int*)(*(nint*)(streams[i] + 16) + 152) != rate)) throw new IOException("The sounds of this clip don't fit together.");
            // A decoder can leave out the samples before the start by itself, but then gets their times wrong.
            var decoders = used.Select(i => OpenDecoder(streams[i], ("flags2", "+skip_manual"))).ToArray();
            var total = (long)Math.Round((end - start) * rate);
            av_seek_frame(input, used[0], (long)(Math.Max(0, start - 0.5) / (*(Ratio*)(streams[used[0]] + 32)).Value), Backward);

            var about = avcodec_parameters_alloc();
            *(int*)about = Audio;
            *(int*)(about + 4) = Aac;
            *(int*)(about + 44) = FloatPlanes;
            *(long*)(about + 48) = Engine.AudioKbps * 1000;
            av_channel_layout_default(about + 128, 2);
            *(int*)(about + 152) = rate;
            var codec = avcodec_find_encoder_by_name("aac");
            if (codec == 0) throw new IOException("No sound encoder works.");
            var encoder = avcodec_alloc_context3(codec);
            Check(avcodec_parameters_to_context(encoder, about));
            Set(encoder, "time_base", $"1/{rate}");
            Set(encoder, "flags", "+global_header");
            Check(avcodec_open2(encoder, codec, 0));

            Check(avformat_alloc_output_context2(&file, 0, "mp4", target));
            var output = file;
            var made = avformat_new_stream(output, 0);
            Check(avcodec_parameters_from_context(*(nint*)(made + 16), encoder));
            *(Ratio*)(made + 32) = new Ratio { Num = 1, Den = rate };
            Check(avio_open(&pb, target, Write));
            *(nint*)(output + 32) = pb;
            Check(avformat_write_header(output, null));

            nint packet = av_packet_alloc(), coded = av_packet_alloc(), frame = av_frame_alloc();
            float[] left = new float[room], right = new float[room]; // a ring, from done on
            var reached = new long[used.Length]; // how far each track is
            long done = 0;
            var said = -1;

            void Encode(nint sound)
            {
                Check(avcodec_send_frame(encoder, sound));
                while (true)
                {
                    var result = avcodec_receive_packet(encoder, coded);
                    if (result is Again or End) return;
                    Check(result);
                    *(int*)(coded + 36) = 0;
                    av_packet_rescale_ts(coded, new Ratio { Num = 1, Den = rate }, *(Ratio*)(made + 32));
                    Check(av_interleaved_write_frame(output, coded));
                }
            }

            void WriteUntil(long until)
            {
                until = Math.Min(until, total);
                while (done < until && (done + block <= until || until == total))
                {
                    var count = (int)Math.Min(block, total - done);
                    var sound = av_frame_alloc();
                    *(int*)(sound + 112) = count;
                    *(int*)(sound + 116) = FloatPlanes;
                    *(int*)(sound + 180) = rate;
                    av_channel_layout_default(sound + 384, 2);
                    Check(av_frame_get_buffer(sound, 0));
                    *(long*)(sound + 136) = done;
                    float* toLeft = ((float**)sound)[0], toRight = ((float**)sound)[1];
                    for (var i = 0; i < count; i++)
                    {
                        var at = (done + i) % room;
                        (toLeft[i], toRight[i]) = (Sound.Limit(left[at]), Sound.Limit(right[at]));
                        left[at] = right[at] = 0;
                    }
                    Encode(sound);
                    av_frame_free(&sound);
                    done += count;
                    var percent = (int)Math.Min(99, done * 100 / total);
                    if (percent > said) Console.WriteLine(said = percent);
                }
            }

            void Decode(int track, nint data)
            {
                if (avcodec_send_packet(decoders[track], data) is < 0 and not End) return; // a damaged piece stays silent
                while (avcodec_receive_frame(decoders[track], frame) >= 0)
                {
                    if (*(int*)(frame + 116) != FloatPlanes) throw new IOException("This kind of sound can't be read.");
                    var count = *(int*)(frame + 112);
                    var pts = *(long*)(frame + 136);
                    var from = pts == long.MinValue ? reached[track] : (long)Math.Round((pts * (*(Ratio*)(streams[used[track]] + 32)).Value - start) * rate);
                    WriteUntil(from + count - room); // only after a long gap in the other tracks
                    float* fromLeft = ((float**)frame)[0], fromRight = *(int*)(frame + 388) > 1 ? ((float**)frame)[1] : fromLeft;
                    var gain = gains[track];
                    for (var i = (int)Math.Clamp(done - from, 0, count); i < count && from + i < total; i++)
                    {
                        left[(from + i) % room] += fromLeft[i] * gain;
                        right[(from + i) % room] += fromRight[i] * gain;
                    }
                    reached[track] = from + count;
                    av_frame_unref(frame);
                }
            }

            while (reached.Min() < total && av_read_frame(input, packet) >= 0)
            {
                var track = Array.IndexOf(used, *(int*)(packet + 36));
                if (track >= 0) Decode(track, packet);
                av_packet_unref(packet);
                WriteUntil(Math.Min(reached.Min(), total - 1)); // the end waits for every track
            }
            for (var track = 0; track < used.Length; track++) Decode(track, 0);
            WriteUntil(total);
            Encode(0);
            Check(av_write_trailer(output));
            Check(avio_closep(&pb));
        }
        finally { if (pb != 0) avio_closep(&pb); }
    }

    // ---- one picture -------------------------------------------------------

    /// <summary>A JPEG of a moment a third into the clip, at most 1280 pixels wide.</summary>
    private static void Picture(string source, string target)
    {
        var input = OpenInput(source);
        var streams = StreamsOf(input);
        var video = Check(av_find_best_stream(input, Video, -1, -1, null, 0));
        var about = *(nint*)(streams[video] + 16);
        var decoder = OpenDecoder(streams[video]);
        av_seek_frame(input, video, *(long*)(streams[video] + 48) / 3, Backward);

        nint packet = av_packet_alloc(), frame = av_frame_alloc();
        var found = false;
        while (!found && av_read_frame(input, packet) >= 0)
        {
            if (*(int*)(packet + 36) == video && avcodec_send_packet(decoder, packet) >= 0) found = avcodec_receive_frame(decoder, frame) >= 0;
            av_packet_unref(packet);
        }
        if (!found)
        {
            avcodec_send_packet(decoder, 0);
            Check(avcodec_receive_frame(decoder, frame));
        }

        int width = *(int*)(frame + 104), height = *(int*)(frame + 108);
        var scale = Math.Min(1, 1280.0 / width);
        int w = (int)(width * scale) / 2 * 2, h = (int)(height * scale) / 2 * 2;
        nint scaler = 0;
        var small = Scaled(frame, w, h, YuvJpeg, ref scaler);
        var codec = avcodec_find_encoder_by_name("mjpeg");
        var encoder = NewEncoder(codec, Mjpeg, about, YuvJpeg, w, h, new Ratio { Num = 25, Den = 1 });
        Set(encoder, "time_base", "1/25");
        Set(encoder, "b", "8000000");
        Set(encoder, "color_range", "pc");
        Check(avcodec_open2(encoder, codec, 0));
        *(long*)(small + 136) = 0;
        Check(avcodec_send_frame(encoder, small));
        Check(avcodec_send_frame(encoder, 0));
        Check(avcodec_receive_packet(encoder, packet));
        File.WriteAllBytes(target, new ReadOnlySpan<byte>((void*)*(nint*)(packet + 24), *(int*)(packet + 32)));
    }

    // ---- shared ------------------------------------------------------------

    private static nint OpenInput(string source)
    {
        nint input = 0;
        Check(avformat_open_input(&input, source, 0, 0));
        Check(avformat_find_stream_info(input, 0));
        return input;
    }

    private static nint[] StreamsOf(nint format) => new ReadOnlySpan<nint>((void*)*(nint*)(format + 48), *(int*)(format + 44)).ToArray();

    private static nint OpenDecoder(nint stream, params (string, string)[] options)
    {
        var about = *(nint*)(stream + 16);
        var codec = avcodec_find_decoder(*(int*)(about + 4));
        if (codec == 0) throw new IOException("This kind of clip can't be read.");
        var decoder = avcodec_alloc_context3(codec);
        Check(avcodec_parameters_to_context(decoder, about));
        Set(decoder, "threads", "0");
        foreach (var (option, value) in options) Set(decoder, option, value);
        Check(avcodec_open2(decoder, codec, 0));
        return decoder;
    }

    private static nint NewEncoder(nint codec, int id, nint source, int pixels, int width, int height, Ratio rate)
    {
        var about = avcodec_parameters_alloc();
        *(int*)about = Video;
        *(int*)(about + 4) = id;
        *(int*)(about + 44) = pixels;
        *(int*)(about + 72) = width;
        *(int*)(about + 76) = height;
        *(Ratio*)(about + 80) = *(Ratio*)(source + 80); // the shape of a pixel
        *(Ratio*)(about + 88) = rate;
        for (var colour = 100; colour <= 116; colour += 4) *(int*)(about + colour) = *(int*)(source + colour);
        var encoder = avcodec_alloc_context3(codec);
        Check(avcodec_parameters_to_context(encoder, about));
        avcodec_parameters_free(&about);
        return encoder;
    }

    private static nint Scaled(nint frame, int width, int height, int pixels, ref nint scaler)
    {
        int fromWidth = *(int*)(frame + 104), fromHeight = *(int*)(frame + 108);
        if (scaler == 0) scaler = sws_getContext(fromWidth, fromHeight, *(int*)(frame + 116), width, height, pixels, Bilinear, 0, 0, 0);
        if (scaler == 0) throw new IOException("These colours can't be converted.");
        var made = av_frame_alloc();
        *(int*)(made + 104) = width;
        *(int*)(made + 108) = height;
        *(int*)(made + 116) = pixels;
        Check(av_frame_get_buffer(made, 0));
        Check(sws_scale(scaler, frame, frame + 64, 0, fromHeight, made, made + 64)); // a frame starts with its planes, then their row sizes
        return made;
    }

    private static void Set(nint context, string option, string value) => av_opt_set(context, option, value, SearchChildren);

    private static int Check(int result)
    {
        if (result >= 0) return result;
        var text = stackalloc byte[128];
        av_strerror(result, text, 128);
        throw new IOException(Marshal.PtrToStringUTF8((nint)text));
    }

    [DllImport(Util)] private static extern void av_log_set_level(int level);
    [DllImport(Util)] private static extern int av_strerror(int error, byte* text, nint size);
    [DllImport(Util)] private static extern int av_opt_set(nint target, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int flags);
    [DllImport(Util)] private static extern int av_dict_set(nint* dictionary, [MarshalAs(UnmanagedType.LPUTF8Str)] string key, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int flags);
    [DllImport(Util)] private static extern void av_channel_layout_default(nint layout, int channels);
    [DllImport(Util)] private static extern nint av_frame_alloc();
    [DllImport(Util)] private static extern int av_frame_get_buffer(nint frame, int align);
    [DllImport(Util)] private static extern void av_frame_unref(nint frame);
    [DllImport(Util)] private static extern void av_frame_free(nint* frame);

    [DllImport(Scale)] private static extern nint sws_getContext(int fromWidth, int fromHeight, int fromPixels, int width, int height, int pixels, int flags, nint a, nint b, nint c);
    [DllImport(Scale)] private static extern int sws_scale(nint scaler, nint planes, nint rows, int y, int height, nint toPlanes, nint toRows);

    [DllImport(Codec)] private static extern nint avcodec_find_decoder(int id);
    [DllImport(Codec)] private static extern nint avcodec_find_encoder_by_name([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Codec)] private static extern nint avcodec_alloc_context3(nint codec);
    [DllImport(Codec)] private static extern void avcodec_free_context(nint* context);
    [DllImport(Codec)] private static extern int avcodec_open2(nint context, nint codec, nint options);
    [DllImport(Codec)] private static extern int avcodec_send_packet(nint context, nint packet);
    [DllImport(Codec)] private static extern int avcodec_receive_frame(nint context, nint frame);
    [DllImport(Codec)] private static extern int avcodec_send_frame(nint context, nint frame);
    [DllImport(Codec)] private static extern int avcodec_receive_packet(nint context, nint packet);
    [DllImport(Codec)] private static extern nint avcodec_parameters_alloc();
    [DllImport(Codec)] private static extern void avcodec_parameters_free(nint* parameters);
    [DllImport(Codec)] private static extern int avcodec_parameters_copy(nint to, nint from);
    [DllImport(Codec)] private static extern int avcodec_parameters_to_context(nint context, nint parameters);
    [DllImport(Codec)] private static extern int avcodec_parameters_from_context(nint parameters, nint context);
    [DllImport(Codec)] private static extern nint av_packet_alloc();
    [DllImport(Codec)] private static extern void av_packet_unref(nint packet);
    [DllImport(Codec)] private static extern void av_packet_rescale_ts(nint packet, Ratio from, Ratio to);

    [DllImport(Format)] private static extern int avformat_open_input(nint* context, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint format, nint options);
    [DllImport(Format)] private static extern int avformat_find_stream_info(nint context, nint options);
    [DllImport(Format)] private static extern int av_find_best_stream(nint context, int type, int wanted, int related, nint* decoder, int flags);
    [DllImport(Format)] private static extern Ratio av_guess_frame_rate(nint context, nint stream, nint frame);
    [DllImport(Format)] private static extern int av_read_frame(nint context, nint packet);
    [DllImport(Format)] private static extern int av_seek_frame(nint context, int stream, long time, int flags);
    [DllImport(Format)] private static extern int avformat_alloc_output_context2(nint* context, nint format, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [DllImport(Format)] private static extern nint avformat_new_stream(nint context, nint codec);
    [DllImport(Format)] private static extern int avio_open(nint* io, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport(Format)] private static extern int avio_closep(nint* io);
    [DllImport(Format)] private static extern int avformat_write_header(nint context, nint* options);
    [DllImport(Format)] private static extern int av_interleaved_write_frame(nint context, nint packet);
    [DllImport(Format)] private static extern int av_write_trailer(nint context);
}
