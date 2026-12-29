// The library has no module format. It adds itself to the global object.
import '../lib/jsqr/jsQR.js';

const interval = 150;
const longestSide = 640;
const longestText = 1000;

// Only one screen uses the camera at a time.
let current = null;

export async function start(video, screen) {
  stop();
  const session = { stream: null };
  current = session;

  try {
    // Undefined when the page is served neither over https nor from localhost.
    const stream = await navigator.mediaDevices.getUserMedia({ video: { facingMode: 'environment' } });
    if (current !== session) {
      turnOff(stream);
      return true;
    }

    session.stream = stream;
    video.srcObject = stream;
    await video.play();
  } catch {
    if (current === session) {
      stop();
    }

    return false;
  }

  read(session, video, screen);
  return true;
}

export function stop() {
  turnOff(current?.stream);
  current = null;
}

function turnOff(stream) {
  stream?.getTracks().forEach(track => track.stop());
}

function read(session, video, screen) {
  const canvas = document.createElement('canvas');
  const context = canvas.getContext('2d', { willReadFrequently: true });

  const next = () => {
    if (current !== session) {
      return;
    }

    if (!video.isConnected) {
      stop();
      return;
    }

    const text = decode(video, canvas, context);
    if (text) {
      stop();
      // Only passed on as text. The server checks it, and the address in it is never opened.
      screen.invokeMethodAsync('CodeReadAsync', text.slice(0, longestText));
      return;
    }

    setTimeout(next, interval);
  };

  next();
}

function decode(video, canvas, context) {
  if (!video.videoWidth) {
    return null;
  }

  const scale = Math.min(1, longestSide / Math.max(video.videoWidth, video.videoHeight));
  canvas.width = Math.round(video.videoWidth * scale);
  canvas.height = Math.round(video.videoHeight * scale);
  context.drawImage(video, 0, 0, canvas.width, canvas.height);
  const image = context.getImageData(0, 0, canvas.width, canvas.height);

  return globalThis.jsQR(image.data, image.width, image.height)?.data;
}
