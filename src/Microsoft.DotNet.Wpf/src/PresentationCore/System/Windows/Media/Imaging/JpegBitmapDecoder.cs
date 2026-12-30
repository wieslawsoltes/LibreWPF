// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

//
//

using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Collections.ObjectModel;
using System.Text;
using Microsoft.Win32.SafeHandles;
using MS.Internal;
using System.Windows.Media;
using StbImageSharp;

namespace System.Windows.Media.Imaging
{
    #region JpegBitmapDecoder

    /// <summary>
    /// The built-in Microsoft Jpeg (Bitmap) Decoder.
    /// </summary>
    public sealed class JpegBitmapDecoder : BitmapDecoder
    {
        /// <summary>
        /// Don't allow construction of a decoder with no params
        /// </summary>
        private JpegBitmapDecoder()
        {
        }

        /// <summary>
        /// Create a JpegBitmapDecoder given the Uri
        /// </summary>
        /// <param name="bitmapUri">Uri to decode</param>
        /// <param name="createOptions">Bitmap Create Options</param>
        /// <param name="cacheOption">Bitmap Caching Option</param>
        public JpegBitmapDecoder(
            Uri bitmapUri,
            BitmapCreateOptions createOptions,
            BitmapCacheOption cacheOption
            ) : base(bitmapUri, createOptions, cacheOption, MILGuidData.GUID_ContainerFormatJpeg)
        {
        }

        /// <summary>
        /// If this decoder cannot handle the bitmap stream, it will throw an exception.
        /// </summary>
        /// <param name="bitmapStream">Stream to decode</param>
        /// <param name="createOptions">Bitmap Create Options</param>
        /// <param name="cacheOption">Bitmap Caching Option</param>
        public JpegBitmapDecoder(
            Stream bitmapStream,
            BitmapCreateOptions createOptions,
            BitmapCacheOption cacheOption
            ) : base(bitmapStream, createOptions, cacheOption, MILGuidData.GUID_ContainerFormatJpeg)
        {
        }

        internal JpegBitmapDecoder(
            BitmapFrame portableFrame,
            Uri baseUri,
            Uri uri,
            Stream stream,
            BitmapCreateOptions createOptions,
            BitmapCacheOption cacheOption
            ) : base(true)
        {
            InitializePortableFrames(baseUri, uri, stream, createOptions, cacheOption, portableFrame);
        }

        /// <summary>
        /// Internal Constructor
        /// </summary>
        internal JpegBitmapDecoder(
            SafeMILHandle decoderHandle,
            BitmapDecoder decoder,
            Uri baseUri,
            Uri uri,
            Stream stream,
            BitmapCreateOptions createOptions,
            BitmapCacheOption cacheOption,
            bool insertInDecoderCache,
            bool originalWritable,
            Stream uriStream,
            UnmanagedMemoryStream unmanagedMemoryStream,
            SafeFileHandle safeFilehandle
            ) : base(decoderHandle, decoder, baseUri, uri, stream, createOptions, cacheOption, insertInDecoderCache, originalWritable, uriStream, unmanagedMemoryStream, safeFilehandle)
        {
        }

        public override BitmapPalette Palette
        {
            get
            {
                return InternalDecoder == null ? null : base.Palette;
            }
        }

        public override ReadOnlyCollection<ColorContext> ColorContexts
        {
            get
            {
                if (InternalDecoder == null)
                {
                    return null;
                }

                return base.ColorContexts;
            }
        }

        public override BitmapSource Thumbnail
        {
            get
            {
                return InternalDecoder == null ? null : base.Thumbnail;
            }
        }

        public override BitmapMetadata Metadata
        {
            get
            {
                return InternalDecoder == null ? null : base.Metadata;
            }
        }

        public override BitmapSource Preview
        {
            get
            {
                return InternalDecoder == null ? null : base.Preview;
            }
        }

        internal static bool TryCreatePortableFrame(
            Stream stream,
            BitmapCreateOptions createOptions,
            BitmapCacheOption cacheOption,
            out BitmapFrame frame)
        {
            frame = null;

            if (stream == null || !stream.CanSeek)
            {
                return false;
            }

            long startPosition = stream.Position;

            try
            {
                Span<byte> signature = stackalloc byte[3];
                if (!TryReadExactly(stream, signature))
                {
                    stream.Position = startPosition;
                    return false;
                }

                if (!IsJpegSignature(signature))
                {
                    stream.Position = startPosition;
                    return false;
                }

                stream.Position = startPosition;
                byte[] jpegBytes = ReadAllRemainingBytes(stream);

                ImageResult image = ImageResult.FromMemory(jpegBytes, ColorComponents.RedGreenBlueAlpha);
                int stride = checked(image.Width * 4);
                byte[] pixels = new byte[checked(stride * image.Height)];
                ConvertRgbaToBgra(image.Data, pixels);

                BitmapSource source = BitmapSource.Create(
                    image.Width,
                    image.Height,
                    96.0,
                    96.0,
                    PixelFormats.Bgra32,
                    null,
                    pixels,
                    stride);
                if (!source.IsFrozen && source.CanFreeze)
                {
                    source.Freeze();
                }

                Dictionary<string, object> queries = new Dictionary<string, object>(StringComparer.Ordinal);
                byte[] exifThumbBytes = null;
                TryParseJpegExifMetadata(jpegBytes, queries, out exifThumbBytes);

                if (!queries.ContainsKey("/app1/ifd/exif/subifd:{uint=40962}"))
                {
                    queries["/app1/ifd/exif/subifd:{uint=40962}"] = (uint)image.Width;
                }
                if (!queries.ContainsKey("/app1/ifd/exif/subifd:{uint=40963}"))
                {
                    queries["/app1/ifd/exif/subifd:{uint=40963}"] = (uint)image.Height;
                }
                if (!queries.ContainsKey("/app1/ifd/exif/subifd:{uint=40961}"))
                {
                    queries["/app1/ifd/exif/subifd:{uint=40961}"] = (ushort)1;
                }
                if (!queries.ContainsKey("/app1/ifd/exif/subifd:{uint=37385}"))
                {
                    queries["/app1/ifd/exif/subifd:{uint=37385}"] = (ushort)0;
                }

                BitmapMetadata metadata = new BitmapMetadata(
                    "jpg",
                    MILGuidData.GUID_ContainerFormatJpeg,
                    queries,
                    readOnly: true);
                if (!metadata.IsFrozen && metadata.CanFreeze)
                {
                    metadata.Freeze();
                }

                BitmapSource thumbnail = TryCreateExifThumbnail(exifThumbBytes)
                    ?? CreateDownsampledThumbnail(pixels, image.Width, image.Height, stride, maxDimension: 160);
                if (thumbnail != null && !thumbnail.IsFrozen && thumbnail.CanFreeze)
                {
                    thumbnail.Freeze();
                }

                frame = BitmapFrame.Create(source, thumbnail, metadata, null);
                if (!frame.IsFrozen && frame.CanFreeze)
                {
                    frame.Freeze();
                }

                return true;
            }
            catch
            {
                stream.Position = startPosition;
                throw;
            }
        }

        internal static bool TryCreatePortableFrameFromUri(
            Uri uri,
            BitmapCreateOptions createOptions,
            BitmapCacheOption cacheOption,
            out BitmapFrame frame)
        {
            return TryCreatePortableFrameFromUri(uri, createOptions, cacheOption, null, out frame);
        }

        internal static bool TryCreatePortableFrameFromUri(
            Uri uri,
            BitmapCreateOptions createOptions,
            BitmapCacheOption cacheOption,
            System.Net.Cache.RequestCachePolicy uriCachePolicy,
            out BitmapFrame frame)
        {
            frame = null;

            if (!BitmapDecoder.TryOpenPortableUriStream(uri, uriCachePolicy, out Stream stream))
            {
                return false;
            }

            using (stream)
            {
                return TryCreatePortableFrame(stream, createOptions, cacheOption, out frame);
            }
        }

        private static void ConvertRgbaToBgra(byte[] source, byte[] target)
        {
            for (int sourceOffset = 0; sourceOffset < source.Length; sourceOffset += 4)
            {
                target[sourceOffset + 0] = source[sourceOffset + 2];
                target[sourceOffset + 1] = source[sourceOffset + 1];
                target[sourceOffset + 2] = source[sourceOffset + 0];
                target[sourceOffset + 3] = source[sourceOffset + 3];
            }
        }

        private static bool IsJpegSignature(ReadOnlySpan<byte> signature)
        {
            return signature.Length >= 3 &&
                signature[0] == 0xFF &&
                signature[1] == 0xD8 &&
                signature[2] == 0xFF;
        }

        private static bool TryReadExactly(Stream stream, Span<byte> buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = stream.Read(buffer.Slice(offset));
                if (read == 0)
                {
                    return false;
                }

                offset += read;
            }

            return true;
        }

        private static byte[] ReadAllRemainingBytes(Stream stream)
        {
            if (stream is MemoryStream ms && ms.TryGetBuffer(out ArraySegment<byte> seg))
            {
                int pos = (int)ms.Position;
                int len = seg.Count - pos;
                if (len >= 0)
                {
                    byte[] copy = new byte[len];
                    Buffer.BlockCopy(seg.Array, seg.Offset + pos, copy, 0, len);
                    ms.Position = seg.Count;
                    return copy;
                }
            }

            using (MemoryStream copyStream = new MemoryStream())
            {
                stream.CopyTo(copyStream);
                return copyStream.ToArray();
            }
        }

        private static BitmapSource TryCreateExifThumbnail(byte[] exifThumbBytes)
        {
            if (exifThumbBytes == null || exifThumbBytes.Length < 4 ||
                exifThumbBytes[0] != 0xFF || exifThumbBytes[1] != 0xD8)
            {
                return null;
            }

            try
            {
                ImageResult thumb = ImageResult.FromMemory(exifThumbBytes, ColorComponents.RedGreenBlueAlpha);
                if (thumb.Width <= 0 || thumb.Height <= 0)
                {
                    return null;
                }

                int stride = checked(thumb.Width * 4);
                byte[] pixels = new byte[checked(stride * thumb.Height)];
                ConvertRgbaToBgra(thumb.Data, pixels);
                return BitmapSource.Create(
                    thumb.Width,
                    thumb.Height,
                    96.0,
                    96.0,
                    PixelFormats.Bgra32,
                    null,
                    pixels,
                    stride);
            }
            catch
            {
                return null;
            }
        }

        private static BitmapSource CreateDownsampledThumbnail(
            byte[] bgraPixels,
            int srcWidth,
            int srcHeight,
            int srcStride,
            int maxDimension)
        {
            if (bgraPixels == null || srcWidth <= 0 || srcHeight <= 0)
            {
                return null;
            }

            int dstWidth;
            int dstHeight;
            if (srcWidth <= maxDimension && srcHeight <= maxDimension)
            {
                dstWidth = srcWidth;
                dstHeight = srcHeight;
            }
            else if (srcWidth >= srcHeight)
            {
                dstWidth = maxDimension;
                dstHeight = Math.Max(1, (int)Math.Round(srcHeight * (double)maxDimension / srcWidth));
            }
            else
            {
                dstHeight = maxDimension;
                dstWidth = Math.Max(1, (int)Math.Round(srcWidth * (double)maxDimension / srcHeight));
            }

            int dstStride = checked(dstWidth * 4);
            byte[] dstPixels = new byte[checked(dstStride * dstHeight)];
            for (int y = 0; y < dstHeight; y++)
            {
                int sy = (int)((long)y * srcHeight / dstHeight);
                int srcRow = sy * srcStride;
                int dstRow = y * dstStride;
                for (int x = 0; x < dstWidth; x++)
                {
                    int sx = (int)((long)x * srcWidth / dstWidth);
                    int si = srcRow + sx * 4;
                    int di = dstRow + x * 4;
                    dstPixels[di + 0] = bgraPixels[si + 0];
                    dstPixels[di + 1] = bgraPixels[si + 1];
                    dstPixels[di + 2] = bgraPixels[si + 2];
                    dstPixels[di + 3] = bgraPixels[si + 3];
                }
            }

            return BitmapSource.Create(
                dstWidth,
                dstHeight,
                96.0,
                96.0,
                PixelFormats.Bgra32,
                null,
                dstPixels,
                dstStride);
        }

        private static void TryParseJpegExifMetadata(
            byte[] jpeg,
            Dictionary<string, object> queries,
            out byte[] thumbnailBytes)
        {
            thumbnailBytes = null;
            if (jpeg == null || jpeg.Length < 12 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
            {
                return;
            }

            int offset = 2;
            while (offset + 4 <= jpeg.Length)
            {
                if (jpeg[offset] != 0xFF)
                {
                    break;
                }

                while (offset < jpeg.Length && jpeg[offset] == 0xFF)
                {
                    offset++;
                }

                if (offset >= jpeg.Length)
                {
                    break;
                }

                byte marker = jpeg[offset++];
                if (marker == 0xD9 || marker == 0xDA)
                {
                    break;
                }

                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
                {
                    continue;
                }

                if (offset + 2 > jpeg.Length)
                {
                    break;
                }

                int segLen = (jpeg[offset] << 8) | jpeg[offset + 1];
                if (segLen < 2 || offset + segLen > jpeg.Length)
                {
                    break;
                }

                int payloadStart = offset + 2;
                int payloadLen = segLen - 2;

                if (marker == 0xE1 && payloadLen > 14 &&
                    jpeg[payloadStart + 0] == (byte)'E' &&
                    jpeg[payloadStart + 1] == (byte)'x' &&
                    jpeg[payloadStart + 2] == (byte)'i' &&
                    jpeg[payloadStart + 3] == (byte)'f' &&
                    jpeg[payloadStart + 4] == 0 &&
                    jpeg[payloadStart + 5] == 0)
                {
                    ReadOnlySpan<byte> tiff = jpeg.AsSpan(payloadStart + 6, payloadLen - 6);
                    ParseExifTiff(tiff, queries, out thumbnailBytes);
                    return;
                }

                offset += segLen;
            }
        }

        private static void ParseExifTiff(
            ReadOnlySpan<byte> tiff,
            Dictionary<string, object> queries,
            out byte[] thumbnailBytes)
        {
            thumbnailBytes = null;
            if (tiff.Length < 8)
            {
                return;
            }

            bool littleEndian;
            if (tiff[0] == (byte)'I' && tiff[1] == (byte)'I')
            {
                littleEndian = true;
            }
            else if (tiff[0] == (byte)'M' && tiff[1] == (byte)'M')
            {
                littleEndian = false;
            }
            else
            {
                return;
            }

            ushort magic = ReadU16(tiff, 2, littleEndian);
            if (magic != 42)
            {
                return;
            }

            uint ifd0Offset = ReadU32(tiff, 4, littleEndian);
            uint exifSubIfdOffset = 0;
            uint ifd1Offset = ParseIfd(tiff, ifd0Offset, littleEndian, "/app1/ifd/exif:{uint=", queries, out exifSubIfdOffset, out _, out _);

            if (exifSubIfdOffset > 0)
            {
                ParseIfd(tiff, exifSubIfdOffset, littleEndian, "/app1/ifd/exif/subifd:{uint=", queries, out _, out _, out _);
            }

            if (ifd1Offset > 0)
            {
                ParseIfd(tiff, ifd1Offset, littleEndian, null, queries, out _, out uint thumbOffset, out uint thumbLength);
                if (thumbOffset > 0 && thumbLength > 0 &&
                    (long)thumbOffset + thumbLength <= tiff.Length)
                {
                    thumbnailBytes = tiff.Slice((int)thumbOffset, (int)thumbLength).ToArray();
                }
            }
        }

        private static uint ParseIfd(
            ReadOnlySpan<byte> tiff,
            uint ifdOffset,
            bool littleEndian,
            string queryPrefix,
            Dictionary<string, object> queries,
            out uint exifSubIfdOffset,
            out uint jpegThumbOffset,
            out uint jpegThumbLength)
        {
            exifSubIfdOffset = 0;
            jpegThumbOffset = 0;
            jpegThumbLength = 0;

            if (ifdOffset > (uint)tiff.Length - 2)
            {
                return 0;
            }

            int pos = (int)ifdOffset;
            ushort count = ReadU16(tiff, pos, littleEndian);
            pos += 2;

            for (int i = 0; i < count; i++)
            {
                if (pos + 12 > tiff.Length)
                {
                    return 0;
                }

                ushort tag = ReadU16(tiff, pos, littleEndian);
                ushort type = ReadU16(tiff, pos + 2, littleEndian);
                uint valueCount = ReadU32(tiff, pos + 4, littleEndian);
                int valueFieldPos = pos + 8;
                pos += 12;

                if (tag == 0x8769)
                {
                    exifSubIfdOffset = ReadU32(tiff, valueFieldPos, littleEndian);
                    continue;
                }

                if (tag == 0x0201)
                {
                    jpegThumbOffset = ReadU32(tiff, valueFieldPos, littleEndian);
                    continue;
                }

                if (tag == 0x0202)
                {
                    jpegThumbLength = ReadU32(tiff, valueFieldPos, littleEndian);
                    continue;
                }

                if (queryPrefix == null || valueCount == 0)
                {
                    continue;
                }

                object value = ReadTiffValue(tiff, type, valueCount, valueFieldPos, littleEndian);
                if (value != null)
                {
                    queries[$"{queryPrefix}{tag}}}"] = value;
                }
            }

            if (pos + 4 <= tiff.Length)
            {
                return ReadU32(tiff, pos, littleEndian);
            }

            return 0;
        }

        private static object ReadTiffValue(
            ReadOnlySpan<byte> tiff,
            ushort type,
            uint count,
            int valueFieldPos,
            bool littleEndian)
        {
            switch (type)
            {
                case 2: // ASCII
                {
                    if (count > 4096)
                    {
                        return null;
                    }

                    int dataPos = count <= 4 ? valueFieldPos : (int)ReadU32(tiff, valueFieldPos, littleEndian);
                    if (dataPos < 0 || (long)dataPos + count > tiff.Length)
                    {
                        return null;
                    }

                    ReadOnlySpan<byte> strBytes = tiff.Slice(dataPos, (int)count);
                    int trimLen = strBytes.Length;
                    while (trimLen > 0 && strBytes[trimLen - 1] == 0)
                    {
                        trimLen--;
                    }

                    return Encoding.ASCII.GetString(strBytes.Slice(0, trimLen));
                }

                case 3: // SHORT (uint16)
                    return ReadU16(tiff, valueFieldPos, littleEndian);

                case 4: // LONG (uint32)
                    return ReadU32(tiff, valueFieldPos, littleEndian);

                case 5: // RATIONAL (2x uint32) -> WIC ulong: low32 = numerator, high32 = denominator
                {
                    uint dataOffset = ReadU32(tiff, valueFieldPos, littleEndian);
                    if ((long)dataOffset + 8 > tiff.Length)
                    {
                        return null;
                    }

                    uint num = ReadU32(tiff, (int)dataOffset, littleEndian);
                    uint den = ReadU32(tiff, (int)dataOffset + 4, littleEndian);
                    if (den == 0)
                    {
                        return null;
                    }

                    return ((ulong)den << 32) | num;
                }

                case 10: // SRATIONAL (2x int32) -> WIC long: low32 = numerator, high32 = denominator
                {
                    uint dataOffset = ReadU32(tiff, valueFieldPos, littleEndian);
                    if ((long)dataOffset + 8 > tiff.Length)
                    {
                        return null;
                    }

                    int num = (int)ReadU32(tiff, (int)dataOffset, littleEndian);
                    int den = (int)ReadU32(tiff, (int)dataOffset + 4, littleEndian);
                    if (den == 0)
                    {
                        return null;
                    }

                    return ((long)den << 32) | (uint)num;
                }

                default:
                    return null;
            }
        }

        private static ushort ReadU16(ReadOnlySpan<byte> data, int offset, bool littleEndian)
        {
            return littleEndian
                ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2))
                : BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
        }

        private static uint ReadU32(ReadOnlySpan<byte> data, int offset, bool littleEndian)
        {
            return littleEndian
                ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4))
                : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        }

        #region Internal Abstract

        /// Need to implement this to derive from the "sealed" object
        internal override void SealObject()
        {
            throw new NotImplementedException();
        }

        #endregion
    }

    #endregion
}
