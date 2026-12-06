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
using System.Composition;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Skia.Helpers;

using AwesomeAssertions;

using ICSharpCode.ILSpy.Commands;
using ICSharpCode.ILSpy.Views.Controls;

using NUnit.Framework;

using SkiaSharp;

namespace ICSharpCode.ILSpy.Tests;

[TestFixture]
public class IconCompositionTests
{
	// An image of a given size that records where it is asked to draw itself. The headless
	// renderer produces no pixels, so the destination is what a test can check.
	sealed class RecordingImage(Size size) : IImage
	{
		public Size Size => size;
		public Rect? Destination { get; private set; }
		public void Draw(DrawingContext context, Rect sourceRect, Rect destRect) => Destination = destRect;
	}

	[AvaloniaTest]
	public void A_Disabled_Icon_Is_Baked_At_The_Size_It_Is_Shown_At()
	{
		// The gray copy of a disabled icon is a bitmap. Made at the image's own size it is
		// shrunk afterwards, which loses thin strokes, and an SVG with a viewBox of some ten
		// thousand units asks for a bitmap of several gigabytes.
		var source = new RecordingImage(new Size(2048, 1024));
		var image = new GrayscaleAwareImage { Width = 16, Height = 16, Source = source };

		image.IsEnabled = false;

		source.Destination.Should().Be(new Rect(0, 0, 16, 8), "the image is drawn at its size on screen");
		var gray = image.Source.Should().BeOfType<GrayscaleAwareImage.GrayCopy>("a disabled icon shows the gray copy").Subject;
		gray.PixelSize.Should().Be(new PixelSize(16, 8));
		gray.Size.Should().Be(new Size(2048, 1024),
			"the gray copy takes the place of the source in layout, whatever its resolution");
	}

	[Test]
	public void The_Gray_Copy_Has_The_Pixels_Of_What_Is_On_Screen()
	{
		var slot = new Size(16, 16);

		GrayscaleAwareImage.GetBakeSize(new Size(16, 16), slot, Stretch.Uniform, StretchDirection.Both, 2)
			.Should().Be(new PixelSize(32, 32), "device pixels at 200 % scaling");
		GrayscaleAwareImage.GetBakeSize(new Size(24, 24), default, Stretch.Uniform, StretchDirection.Both, 1)
			.Should().Be(new PixelSize(24, 24), "an image the control gives no size is shown at its own");
		GrayscaleAwareImage.GetBakeSize(new Size(48, 48), slot, Stretch.None, StretchDirection.Both, 1)
			.Should().Be(new PixelSize(48, 48), "unstretched, the control shows a part of the image at its own size");
		GrayscaleAwareImage.GetBakeSize(new Size(32, 16), slot, Stretch.Fill, StretchDirection.Both, 1)
			.Should().Be(new PixelSize(16, 16), "filling changes the proportions");
		GrayscaleAwareImage.GetBakeSize(new Size(27600, 13800), default, Stretch.Uniform, StretchDirection.Both, 1)
			.Should().Be(new PixelSize(1024, 512), "the copy stays small however large the image's own units are");
	}

	[AvaloniaTest]
	public void A_Disabled_Image_Without_A_Size_Gets_A_Bounded_Gray_Copy()
	{
		// Neither sized nor laid out, the control has only the image's own size to go by, and
		// for an SVG that can be any number of units.
		var image = new GrayscaleAwareImage { IsEnabled = false, Source = new RecordingImage(new Size(4096, 2048)) };

		var gray = image.Source.Should().BeOfType<GrayscaleAwareImage.GrayCopy>().Subject;
		gray.PixelSize.Should().Be(new PixelSize(1024, 512));
		gray.Size.Should().Be(new Size(4096, 2048));
	}

	[AvaloniaTest]
	public void The_Gray_Copy_Follows_The_Layout()
	{
		// A control that is disabled before it is laid out makes its gray copy from the image's
		// own size. Once it knows the size it shows the image at, the copy is made again.
		var image = new GrayscaleAwareImage { IsEnabled = false, Source = new RecordingImage(new Size(64, 64)) };
		image.Source.Should().BeOfType<GrayscaleAwareImage.GrayCopy>().Which.PixelSize.Should().Be(new PixelSize(64, 64));

		image.Measure(new Size(16, 16));
		image.Arrange(new Rect(0, 0, 16, 16));

		image.Source.Should().BeOfType<GrayscaleAwareImage.GrayCopy>().Which.PixelSize.Should().Be(new PixelSize(16, 16));
	}

	[AvaloniaTest]
	public void A_Menu_Bitmap_Keeps_The_Proportions_Of_Its_Image()
	{
		var wide = new RecordingImage(new Size(32, 16));

		Images.RenderToBitmap(wide, 16).Should().NotBeNull();

		wide.Destination.Should().Be(new Rect(0, 4, 16, 8), "the image is fitted and centered, not stretched");
	}

	[Test]
	public void LoadBitmap_Keeps_The_Signature_Plugins_Were_Compiled_Against()
	{
		// A plugin built against an earlier ILSpy binds to this exact signature at run time.
		typeof(Images).GetMethod(nameof(Images.LoadBitmap), [typeof(string), typeof(int)])
			.Should().NotBeNull();
	}

	[AvaloniaTest]
	public void An_Svg_Without_A_Size_Is_Not_An_Icon()
	{
		// Height in em and no width is how some icon sets ship their files. Svg.Skia gives such
		// a picture no extent, and an image without extent draws nothing: the toolbar button
		// would be blank instead of falling back to its text.
		AssetLoader.Exists(new Uri("avares://ILSpy.Tests/Resources/EmHeightOnly.svg"))
			.Should().BeTrue("the file is embedded, so what follows is not about a missing resource");

		Images.ResolveByPath("Resources/EmHeightOnly.svg", typeof(IconCompositionTests).Assembly)
			.Should().BeNull();

		var entry = new ExportFactory<ICommand, ToolbarCommandMetadata>(
			() => Tuple.Create<ICommand, Action>(new NoOpCommand(), () => { }),
			new ToolbarCommandMetadata { ToolTip = "Sizeless", ToolbarIcon = "Resources/EmHeightOnly.svg" });
		var button = MainToolBar.BuildButton(entry);
		button.Should().NotBeNull();
		button!.Content.Should().Be("Sizeless", "a button without an icon shows its text");
	}

	sealed class NoOpCommand : SimpleCommand
	{
		public override void Execute(object? parameter) { }
	}

	// Shows the image in a 16 x 16 Image control and has Skia draw that control. The suite's
	// own renderer is the headless one, which calls no IImage.Draw and produces no pixels.
	static async Task<SKBitmap> DrawWithSkia(IImage source)
	{
		var image = new Image { Source = source, Width = 16, Height = 16 };
		image.Measure(new Size(16, 16));
		image.Arrange(new Rect(0, 0, 16, 16));
		var bitmap = new SKBitmap(16, 16);
		using var canvas = new SKCanvas(bitmap);
		canvas.Clear(SKColors.Transparent);
		await DrawingContextHelper.RenderAsync(canvas, image, new Rect(0, 0, 16, 16), new Vector(96, 96));
		return bitmap;
	}

	[AvaloniaTest]
	public async Task An_Svg_Whose_ViewBox_Does_Not_Start_At_The_Origin_Is_Drawn_Inside_Its_Destination()
	{
		// For an em-sized SVG the picture keeps the coordinates of its viewBox, here
		// "0 -960 960 960" with the left half filled.
		var icon = Images.ResolveByPath("Resources/OffsetViewBox.svg", typeof(IconCompositionTests).Assembly);
		icon.Should().NotBeNull();

		using var bitmap = await DrawWithSkia(icon!);

		bitmap.GetPixel(4, 8).Alpha.Should().Be(255, "the filled left half lands in the destination");
		bitmap.GetPixel(12, 8).Alpha.Should().Be(0, "the empty right half stays empty");
	}

	[AvaloniaTest]
	public async Task A_Built_In_Icon_Is_Drawn()
	{
		using var bitmap = await DrawWithSkia(Images.Open);

		Enumerable.Range(0, 16).SelectMany(x => Enumerable.Range(0, 16).Select(y => bitmap.GetPixel(x, y).Alpha))
			.Should().Contain(alpha => alpha > 0, "the icon leaves pixels in its destination");
	}

	[AvaloniaTest]
	public void An_Icon_Path_Matches_Its_Resource_Whatever_The_Case()
	{
		// WPF resource names were not case-sensitive, and a plugin's metadata was written for it.
		var assembly = typeof(IconCompositionTests).Assembly;

		Images.ResolveByPath("resources/offsetviewbox.SVG", assembly).Should().NotBeNull()
			.And.Subject.As<IImage>().Size.Should().Be(new Size(960, 960), "it is the SVG under that name");
	}

	[AvaloniaTest]
	public async Task Preload_Parses_Every_Svg_Icon_Off_The_UI_Thread_And_The_Getters_Reuse_It()
	{
		// Startup parses the icon set on a thread-pool thread; the property getters on the UI
		// thread then only wrap what is already parsed. The preload must therefore cover every
		// SVG shipped in the icon folder, and a getter must hand out one stable instance.
		int svgAssets = AssetLoader.GetAssets(new Uri("avares://ILSpy/Assets/Icons/"), null)
			.Count(uri => uri.AbsolutePath.EndsWith(".svg", StringComparison.Ordinal));
		svgAssets.Should().BeGreaterThan(0, "the icon folder is an Avalonia resource");

		await Task.Run(Images.PreloadSvgs);

		Images.ParsedSvgCount.Should().Be(svgAssets, "every SVG icon must be parsed by the preload");
		Images.Assembly.Should().BeSameAs(Images.Assembly, "getters cache their image");
		Images.ResolveByPath("Images/Assembly").Should().BeSameAs(Images.Assembly,
			"metadata icon paths resolve to the same cached image");
	}

	[AvaloniaTest]
	public async Task An_Icon_First_Requested_On_A_Worker_Thread_Still_Renders_On_The_UI_Thread()
	{
		// Tree nodes and search results resolve their icons on decompiler worker threads, so
		// a getter may well run there first. The image it builds must not be owned by that
		// thread, or the UI thread throws when it measures and draws it.
		var icon = await Task.Run(() => Images.Interface);

		icon.Should().BeSameAs(Images.Interface, "the worker's instance is the cached one");
		icon.Size.Should().NotBe(default(Size), "the icon exposes its SVG dimensions");
		Images.RenderToBitmap(icon).Should().NotBeNull("the UI thread can draw it");
	}

	[AvaloniaTest]
	public void Public_Method_Has_No_Overlays_And_Full_Sized_Base()
	{
		// Public members are the unmarked default — no accessibility overlay glyph and no
		// shrinkdown; the base image renders 1:1.

		// Arrange + Act — request a Public Method icon.
		var icon = (LayeredImage)Images.GetIcon(Images.Method, AccessOverlayIcon.Public);

		// Assert — base is the Method bitmap, no overlays, full scale.
		icon.BaseImage.Should().BeSameAs(Images.Method);
		icon.Overlays.Should().BeEmpty();
		icon.BaseScale.Should().Be(1.0);
	}

	[AvaloniaTest]
	public void Private_Method_Composes_Method_Plus_OverlayPrivate_At_80_Percent()
	{
		// Adding an accessibility overlay (Private here) shrinks the base to 80% so the overlay
		// glyph has visual room to sit in the bottom-right corner.

		// Arrange + Act — request a Private Method icon.
		var icon = (LayeredImage)Images.GetIcon(Images.Method, AccessOverlayIcon.Private);

		// Assert — base shrinks to 0.8, exactly one overlay (the Private padlock).
		icon.BaseImage.Should().BeSameAs(Images.Method);
		icon.BaseScale.Should().Be(0.8);
		icon.Overlays.Should().Equal(Images.OverlayPrivate);
	}

	[AvaloniaTest]
	public void Static_Public_Field_Composes_Field_Plus_OverlayStatic_At_80_Percent()
	{
		// `static` adds a Static overlay glyph even when the member is Public — any non-default
		// modifier triggers the 0.8 base shrink.

		// Arrange + Act — request a static Public Field icon.
		var icon = (LayeredImage)Images.GetIcon(Images.Field, AccessOverlayIcon.Public, isStatic: true);

		// Assert — base shrinks to 0.8 with just the Static glyph layered on top.
		icon.BaseImage.Should().BeSameAs(Images.Field);
		icon.BaseScale.Should().Be(0.8);
		icon.Overlays.Should().Equal(Images.OverlayStatic);
	}

	[AvaloniaTest]
	public void Extension_Method_Composes_Method_Plus_OverlayExtension_At_80_Percent()
	{
		// Extension methods get the dedicated Extension overlay even when the member is Public.

		// Arrange + Act — request a Public extension Method icon.
		var icon = (LayeredImage)Images.GetIcon(Images.Method, AccessOverlayIcon.Public, isExtension: true);

		// Assert — base shrinks to 0.8 with the Extension glyph as the lone overlay.
		icon.BaseImage.Should().BeSameAs(Images.Method);
		icon.BaseScale.Should().Be(0.8);
		icon.Overlays.Should().Equal(Images.OverlayExtension);
	}

	[AvaloniaTest]
	public void Static_Private_Method_Layers_Static_Then_Private_Over_Method_At_80_Percent()
	{
		// Order matters: the layering sequence (extension → static → accessibility) determines
		// which glyphs end up on top when corners overlap. A static private method must layer
		// Static under Private so the accessibility glyph remains visible.

		// Arrange + Act — request a static Private Method icon.
		var icon = (LayeredImage)Images.GetIcon(Images.Method, AccessOverlayIcon.Private, isStatic: true);

		// Assert — overlays are Static followed by Private (back-to-front draw order).
		icon.BaseImage.Should().BeSameAs(Images.Method);
		icon.BaseScale.Should().Be(0.8);
		icon.Overlays.Should().Equal(Images.OverlayStatic, Images.OverlayPrivate);
	}

	[AvaloniaTest]
	public void Static_Extension_Method_Layers_Extension_Then_Static_Then_Internal()
	{
		// All three modifiers at once exercises the full layering rule: extension → static →
		// accessibility, in that draw order.

		// Arrange + Act — request an internal static extension Method icon.
		var icon = (LayeredImage)Images.GetIcon(Images.Method, AccessOverlayIcon.Internal,
			isStatic: true, isExtension: true);

		// Assert — three overlays in the documented order.
		icon.BaseImage.Should().BeSameAs(Images.Method);
		icon.BaseScale.Should().Be(0.8);
		icon.Overlays.Should().Equal(Images.OverlayExtension, Images.OverlayStatic, Images.OverlayInternal);
	}

	[AvaloniaTest]
	public void Protected_Event_Composes_Event_Plus_OverlayProtected()
	{
		// Sanity-check that the same composition rules apply across base bitmaps (Event here,
		// not just Method/Field).

		// Arrange + Act — request a Protected Event icon.
		var icon = (LayeredImage)Images.GetIcon(Images.Event, AccessOverlayIcon.Protected);

		// Assert — base shrinks to 0.8 with the Protected glyph as the lone overlay.
		icon.BaseImage.Should().BeSameAs(Images.Event);
		icon.BaseScale.Should().Be(0.8);
		icon.Overlays.Should().Equal(Images.OverlayProtected);
	}

	[AvaloniaTest]
	public void GetIcon_Caches_Same_Composition()
	{
		// Decompiling a large assembly produces hundreds of identically-decorated members;
		// GetIcon must memoise on (base, overlay, isStatic, isExtension) so we don't recreate
		// the same LayeredImage repeatedly.

		// Arrange + Act — request the same composition twice.
		var first = Images.GetIcon(Images.Property, AccessOverlayIcon.Internal);
		var second = Images.GetIcon(Images.Property, AccessOverlayIcon.Internal);

		// Assert — reference equality proves caching.
		first.Should().BeSameAs(second, "GetIcon must memoise by (base, overlay, isStatic, isExtension)");
	}
}
