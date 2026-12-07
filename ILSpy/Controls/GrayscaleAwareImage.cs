// Copyright (c) 2026 AlphaSierraPapa for the SharpDevelop Team
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this
// software and associated documentation files (the "Software"), to deal in the Software
// without restriction, including without limitation the rights to use, copy, modify, merge,
// publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons
// to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or
// substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED,
// INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR
// PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE
// FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER
// DEALINGS IN THE SOFTWARE.

using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace ICSharpCode.ILSpy.Views.Controls
{
	/// <summary>
	/// An <see cref="Image"/> that swaps in a desaturated copy of its <see cref="Image.Source"/>
	/// whenever the control is effectively disabled — i.e. the templated parent (a toolbar Button
	/// / ToggleButton / SplitButton) is disabled, propagated through <c>IsEffectivelyEnabled</c>.
	/// The grayscale copy is baked per source and shown size by rendering the original <see cref="IImage"/>
	/// into a <see cref="RenderTargetBitmap"/> and applying a BT.601 luma transform to the pixels.
	/// Caching is per instance: the same <see cref="Image.Source"/> reference will be re-baked if
	/// the user reuses the control with a different image.
	/// </summary>
	public sealed class GrayscaleAwareImage : Image
	{
		static GrayscaleAwareImage()
		{
			SourceProperty.Changed.AddClassHandler<GrayscaleAwareImage>(static (c, e) => c.OnSourceChanged(e));
			IsEffectivelyEnabledProperty.Changed.AddClassHandler<GrayscaleAwareImage>(static (c, _) => c.UpdateEffectiveSource());
			// The gray copy is made for the size it is shown at, which a control that starts out
			// disabled only learns when it is laid out.
			// shortcut: a change of the render scaling alone (window moved to another monitor) keeps
			// the copy made for the old scaling, re-bake on TopLevel.ScalingChanged if it shows as blur.
			BoundsProperty.Changed.AddClassHandler<GrayscaleAwareImage>(static (c, _) => {
				if (!c.IsEffectivelyEnabled)
					c.UpdateEffectiveSource();
			});
		}

		IImage? originalSource;
		GrayCopy? grayscaleCache;
		bool suppressSourceCallback;

		void OnSourceChanged(AvaloniaPropertyChangedEventArgs e)
		{
			// Re-entrancy guard: SetSourceInternal triggers the property-changed handler too.
			if (suppressSourceCallback)
				return;
			originalSource = e.NewValue as IImage;
			grayscaleCache = null;
			UpdateEffectiveSource();
		}

		void UpdateEffectiveSource()
		{
			if (originalSource is null)
				return;
			if (IsEffectivelyEnabled)
			{
				SetSourceInternal(originalSource);
			}
			else
			{
				var size = originalSource.Size;
				if (size.Width > 0 && size.Height > 0)
				{
					// Where the control shows the image: its bounds once laid out, before that the
					// size it was given. NaN and zero stand for not known.
					var box = new Size(
						Bounds.Width > 0 ? Bounds.Width : Width,
						Bounds.Height > 0 ? Bounds.Height : Height);
					var pixelSize = GetBakeSize(size, box, Stretch, StretchDirection, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
					if (grayscaleCache?.PixelSize != pixelSize)
						grayscaleCache = BakeGrayscale(originalSource, pixelSize);
				}
				// Fall back to the original on bake failure (e.g. zero-sized source) so the
				// button still has a recognisable icon, just not desaturated.
				SetSourceInternal((IImage?)grayscaleCache ?? originalSource);
			}
		}

		void SetSourceInternal(IImage source)
		{
			suppressSourceCallback = true;
			try
			{ Source = source; }
			finally { suppressSourceCallback = false; }
		}

		static GrayCopy BakeGrayscale(IImage source, PixelSize pixelSize)
		{
			var size = source.Size;
			using var rtb = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
			using (var ctx = rtb.CreateDrawingContext())
			{
				source.Draw(ctx, new Rect(size), new Rect(0, 0, pixelSize.Width, pixelSize.Height));
			}

			var target = new WriteableBitmap(pixelSize, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
			using (var fb = target.Lock())
			{
				int stride = fb.RowBytes;
				int byteCount = stride * pixelSize.Height;
				rtb.CopyPixels(new PixelRect(pixelSize), fb.Address, byteCount, stride);
				ApplyLuma(fb.Address, pixelSize, stride);
			}
			return new GrayCopy(target, size);
		}

		/// <summary>
		/// A baked bitmap that has the size of the image it was made from, so that it is measured,
		/// stretched and cropped like that image, however many pixels it holds. (A bitmap's own
		/// resolution cannot do this: the Skia backend reads a source rectangle as pixels.)
		/// </summary>
		internal sealed class GrayCopy(Bitmap bitmap, Size size) : IImage
		{
			internal PixelSize PixelSize => bitmap.PixelSize;

			public Size Size => size;

			public void Draw(DrawingContext context, Rect sourceRect, Rect destRect)
				=> context.DrawImage(bitmap,
					sourceRect * new Vector(bitmap.PixelSize.Width / size.Width, bitmap.PixelSize.Height / size.Height),
					destRect);
		}

		// No gray copy is larger than this on its longer side. An SVG's own size is whatever its
		// viewBox says, tens of thousands of units for some icon sets.
		const int MaxBakePixels = 1024;

		/// <summary>
		/// The device pixels an image of size <paramref name="source"/> covers when an Image
		/// control of size <paramref name="box"/> shows it. A vector source baked at that size is
		/// rasterized the way the enabled icon is, instead of being shrunk as a bitmap, which
		/// loses thin strokes. A dimension of the box that is not positive is not known yet.
		/// </summary>
		internal static PixelSize GetBakeSize(Size source, Size box, Stretch stretch, StretchDirection direction, double renderScaling)
		{
			// The stretch calculation takes infinity for "no constraint"; with none at all the
			// image is shown at its own size.
			box = new Size(
				box.Width > 0 ? box.Width : double.PositiveInfinity,
				box.Height > 0 ? box.Height : double.PositiveInfinity);
			var shown = source * stretch.CalculateScaling(box, source, direction) * renderScaling;
			double cap = Math.Min(1, MaxBakePixels / Math.Max(shown.Width, shown.Height));
			return new PixelSize(
				Math.Max(1, (int)Math.Round(shown.Width * cap)),
				Math.Max(1, (int)Math.Round(shown.Height * cap)));
		}

		static unsafe void ApplyLuma(IntPtr address, PixelSize pixelSize, int stride)
		{
			// BT.601 luma weights × 256 = (77, 150, 29) for R, G, B. In premultiplied BGRA the
			// channels are (B, G, R, A) and luma is linear in α, so the same weighted sum works
			// without an unpremul/repremul round-trip.
			byte* basePtr = (byte*)address;
			for (int y = 0; y < pixelSize.Height; y++)
			{
				byte* row = basePtr + y * stride;
				for (int x = 0; x < pixelSize.Width; x++)
				{
					byte* px = row + x * 4;
					int luma = (77 * px[2] + 150 * px[1] + 29 * px[0]) >> 8;
					if (luma > 255)
						luma = 255;
					byte y8 = (byte)luma;
					px[0] = y8;
					px[1] = y8;
					px[2] = y8;
				}
			}
		}
	}
}
