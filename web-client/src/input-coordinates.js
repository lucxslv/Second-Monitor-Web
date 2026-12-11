/**
 * Computes normalized [0.0, 1.0] coordinates relative to the actual rendered video frame
 * inside a <video> element with CSS object-fit: contain (accounting for letterbox/pillarbox).
 */
export function computeNormalizedVideoCoordinates(clientX, clientY, rect, videoWidth, videoHeight) {
  if (!rect || rect.width <= 0 || rect.height <= 0) {
    return { normX: 0.5, normY: 0.5, insideContent: false };
  }

  const intrinsicWidth = videoWidth > 0 ? videoWidth : rect.width;
  const intrinsicHeight = videoHeight > 0 ? videoHeight : rect.height;

  const containerRatio = rect.width / rect.height;
  const videoRatio = intrinsicWidth / intrinsicHeight;

  let contentWidth = rect.width;
  let contentHeight = rect.height;
  let offsetX = 0;
  let offsetY = 0;

  if (containerRatio > videoRatio) {
    // Pillarbox (vertical black bars on left and right)
    contentHeight = rect.height;
    contentWidth = contentHeight * videoRatio;
    offsetX = (rect.width - contentWidth) / 2;
  } else if (containerRatio < videoRatio) {
    // Letterbox (horizontal black bars on top and bottom)
    contentWidth = rect.width;
    contentHeight = contentWidth / videoRatio;
    offsetY = (rect.height - contentHeight) / 2;
  }

  const rawX = (clientX - (rect.left + offsetX)) / contentWidth;
  const rawY = (clientY - (rect.top + offsetY)) / contentHeight;

  const insideContent = rawX >= 0 && rawX <= 1 && rawY >= 0 && rawY <= 1;
  const normX = Number(Math.min(1, Math.max(0, rawX)).toFixed(4));
  const normY = Number(Math.min(1, Math.max(0, rawY)).toFixed(4));

  return { normX, normY, insideContent };
}
