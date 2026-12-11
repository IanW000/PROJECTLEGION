'use strict';

const fs = require('node:fs/promises');
const path = require('node:path');
const { withBrowser, writePng } = require('./capture-b3.cjs');

const wanted = [0, 263, 264, 367, 368, 435, 436, 839, 840, 959];
const captures = new Set([0, 264, 368, 436, 840, 959]);
const tickAt = index => index < 120 ? 0 : index < 840 ? Math.floor((index - 120) / 4) : 180;

function readVideo(data) {
  const u32 = offset => data.readUInt32BE(offset);
  function boxes(start, end) {
    const result = {};
    for (let offset = start; offset + 8 <= end;) {
      const size = u32(offset);
      const type = data.toString('ascii', offset + 4, offset + 8);
      if (size < 8 || offset + size > end) throw Error('Invalid MP4 box: ' + type);
      result[type] = { start: offset + 8, end: offset + size };
      offset += size;
    }
    return result;
  }
  const file = boxes(0, data.length);
  const moov = boxes(file.moov.start, file.moov.end);
  const track = boxes(moov.trak.start, moov.trak.end);
  const media = boxes(track.mdia.start, track.mdia.end);
  const minf = boxes(media.minf.start, media.minf.end);
  const table = boxes(minf.stbl.start, minf.stbl.end);
  const mdhd = media.mdhd.start;
  if (data[mdhd] !== 0) throw Error('Unsupported media header version');
  const timescale = u32(mdhd + 12);
  const duration = u32(mdhd + 16);
  const avc = boxes(table.stsd.start + 8, table.stsd.end).avc1;
  const width = data.readUInt16BE(avc.start + 24);
  const height = data.readUInt16BE(avc.start + 26);
  const child = boxes(avc.start + 78, avc.end);
  const description = data.subarray(child.avcC.start, child.avcC.end);
  const codec = 'avc1.' + description.subarray(1, 4).toString('hex');
  const sampleSize = table.stsz.start + 4;
  const constantSize = u32(sampleSize);
  const count = u32(sampleSize + 4);
  function entries(box, fields, signedLast = false) {
    const start = box.start + 8;
    return Array.from({ length: u32(box.start + 4) }, (_, i) =>
      Array.from({ length: fields }, (_, j) => {
        const offset = start + (i * fields + j) * 4;
        return signedLast && j === fields - 1 ? data.readInt32BE(offset) : u32(offset);
      }));
  }
  const durations = entries(table.stts, 2).flatMap(([repeat, step]) => Array(repeat).fill(step));
  const offsets = table.ctts ? entries(table.ctts, 2, data[table.ctts.start] === 1)
    .flatMap(([repeat, step]) => Array(repeat).fill(step)) : Array(count).fill(0);
  const chunks = entries(table.stco, 1).flat();
  const layouts = entries(table.stsc, 3);
  const sync = table.stss ? new Set(entries(table.stss, 1).flat()) : null;
  if (width !== 1920 || height !== 1080 || count !== 960 || durations.length !== count ||
      offsets.length !== count || duration !== 32 * timescale ||
      durations.some(value => value * 30 !== timescale)) throw Error('MP4 metadata does not match contract');
  let sample = 0, decodeTime = 0, layout = 0;
  const packets = [];
  for (let chunk = 0; chunk < chunks.length; chunk++) {
    if (layouts[layout + 1]?.[0] === chunk + 1) layout++;
    let offset = chunks[chunk];
    for (let i = 0; i < layouts[layout][1]; i++) {
      const length = constantSize || u32(sampleSize + 8 + sample * 4);
      if (offset < file.mdat.start || offset + length > file.mdat.end) throw Error('Sample outside mdat');
      packets.push({
        offset, length, key: !sync || sync.has(sample + 1), presentation: decodeTime + offsets[sample]
      });
      offset += length;
      decodeTime += durations[sample++];
    }
  }
  if (sample !== count) throw Error('Sample table count mismatch');
  const first = Math.min(...packets.map(packet => packet.presentation));
  for (const packet of packets) packet.index = (packet.presentation - first) * 30 / timescale;
  if (new Set(packets.map(packet => packet.index)).size !== count ||
      packets.some(packet => !Number.isInteger(packet.index) || packet.index < 0 || packet.index >= count)) {
    throw Error('Presentation timestamps are not contiguous');
  }
  return { codec, width, height, count, timescale, durationSeconds: duration / timescale,
    frameRate: 30, description: description.toString('base64'), packets };
}

async function decodeVideo(input) {
  const bytes = text => Uint8Array.from(atob(text), char => char.charCodeAt(0));
  const source = bytes(input.file);
  const picture = document.createElement('canvas');
  picture.width = input.width;
  picture.height = input.height;
  const context = picture.getContext('2d', { willReadFrequently: true });
  const sample = document.createElement('canvas');
  sample.width = 96;
  sample.height = 54;
  const small = sample.getContext('2d', { willReadFrequently: true });
  const formats = new Set(), seen = new Set(), blanks = [], frames = {};
  let decoderError;
  const decoder = new VideoDecoder({
    error: error => { decoderError = String(error); },
    output: frame => {
      const index = frame.timestamp;
      formats.add(frame.format);
      seen.add(index);
      small.drawImage(frame, 0, 0, sample.width, sample.height);
      const pixels = small.getImageData(0, 0, sample.width, sample.height).data;
      let bright = 0;
      for (let i = 0; i < pixels.length; i += 4) {
        if (Math.max(pixels[i], pixels[i + 1], pixels[i + 2]) > 100) bright++;
      }
      if (bright < 20) blanks.push(index);
      if (input.wanted.includes(index)) {
        context.drawImage(frame, 0, 0);
        frames[index] = picture.toDataURL('image/png');
      }
      frame.close();
    }
  });
  decoder.configure({ codec: input.codec, codedWidth: input.width, codedHeight: input.height,
    hardwareAcceleration: 'prefer-software', description: bytes(input.description) });
  for (const packet of input.packets) {
    decoder.decode(new EncodedVideoChunk({
      type: packet.key ? 'key' : 'delta', timestamp: packet.index,
      data: source.subarray(packet.offset, packet.offset + packet.length)
    }));
    while (decoder.decodeQueueSize > 12) {
      if (decoderError) throw Error(decoderError);
      await new Promise(resolve => setTimeout(resolve, 10));
    }
  }
  await decoder.flush();
  decoder.close();
  if (decoderError) throw Error(decoderError);
  return { frames, decoded: seen.size, formats: [...formats], blanks };
}

async function compareImages(pairs) {
  const surface = new OffscreenCanvas(1920, 1080);
  const ctx = surface.getContext('2d', { willReadFrequently: true });
  async function pixels(uri) {
    const bitmap = await createImageBitmap(await (await fetch(uri)).blob());
    ctx.drawImage(bitmap, 0, 0);
    bitmap.close();
    return ctx.getImageData(0, 0, 1920, 1080).data;
  }
  const result = [];
  for (const { index, expected, actual } of pairs) {
    const a = await pixels(expected), b = await pixels(actual);
    let sum = 0;
    for (let i = 0; i < a.length; i += 4) {
      sum += Math.abs(a[i] - b[i]) + Math.abs(a[i + 1] - b[i + 1]) + Math.abs(a[i + 2] - b[i + 2]);
    }
    result.push({ index, meanAbsoluteRgbError: sum / (1920 * 1080 * 3) });
  }
  return result;
}

async function checkPlayback(base64) {
  const video = document.createElement('video');
  const bytes = Uint8Array.from(atob(base64), char => char.charCodeAt(0));
  const url = URL.createObjectURL(new Blob([bytes], { type: 'video/mp4' }));
  video.src = url;
  video.muted = true;
  try {
    await video.play();
    await new Promise(resolve => setTimeout(resolve, 1000));
    if (video.error || video.currentTime <= 0 || video.duration !== 32) throw Error('HTML video playback failed');
    return { duration: video.duration, advancedSeconds: video.currentTime, width: video.videoWidth, height: video.videoHeight };
  } finally {
    video.pause();
    URL.revokeObjectURL(url);
  }
}

async function verify() {
  if (!process.argv[2]) throw Error('Usage: node verify-b3.cjs <scratch-dir> [video.mp4]');
  const root = path.resolve(process.argv[2]);
  const video = process.argv[3] || path.join(__dirname, '../media/M3D2-S1-Evidence-Replay.mp4');
  const file = await fs.readFile(video);
  const { description, packets, ...metadata } = readVideo(file);
  await withBrowser(async evaluate => {
    const input = { ...metadata, description, packets, wanted, file: file.toString('base64') };
    const playback = await evaluate('(' + checkPlayback + ')(' + JSON.stringify(input.file) + ')');
    const decoded = await evaluate('(' + decodeVideo + ')(' + JSON.stringify(input) + ')');
    if (decoded.decoded !== 960 || decoded.blanks.length) throw Error('Incomplete decode or blank frames');
    const comparisons = [];
    for (const index of wanted) {
      const tick = tickAt(index);
      const captured = await fs.readFile(path.join(root, 'B3-source', 'tick-' + String(tick).padStart(3, '0') + '.png'));
      const pairs = [{ index, expected: 'data:image/png;base64,' + captured.toString('base64'), actual: decoded.frames[index] }];
      if (captures.has(index)) {
        const baseline = await fs.readFile(path.join(__dirname, 'previews', 'B2-tick-' + String(tick).padStart(3, '0') + '.png'));
        pairs.push({ index, expected: 'data:image/png;base64,' + baseline.toString('base64'), actual: decoded.frames[index] });
      }
      const [comparison, baseline] = await evaluate('(' + compareImages + ')(' + JSON.stringify(pairs) + ')');
      comparisons.push({ ...comparison, tick, approvedB2RgbError: baseline?.meanAbsoluteRgbError });
      if (comparison.meanAbsoluteRgbError > 3 || baseline?.meanAbsoluteRgbError > 3) {
        throw Error('Unexpected visual difference at frame ' + index);
      }
      if (captures.has(index)) {
        await writePng(path.join(root, 'B3-video-frame-' + String(index).padStart(3, '0') + '.png'), decoded.frames[index]);
      }
    }
    console.log(JSON.stringify({ ...metadata, bytes: file.length,
      playback, decoded: decoded.decoded, formats: decoded.formats, blanks: decoded.blanks, comparisons }, null, 2));
  }, root);
}

verify().catch(error => { console.error(error); process.exitCode = 1; });
