// UE 5.5, Stalker2 Win64. Generated from the slot tables in Materials_unversioned_schema.md.
// Each row is a cooked property, in derived-first order. Preserve static array
// elements as separate rows. Immutable math types are handled by MaterialReader.
namespace UnrealEngine5.Formats;

internal enum MaterialFieldType
{
	Bool, Byte, Int8, Int32, UInt16, UInt32, UInt64, Float, Object, FName, SoftObjectPath,
	Guid, LinearColor, Vector4d, IntPoint, MaterialLayersFunctionsTree,
	MaterialInstanceConstant,
	MaterialOverrideNanite,
	ScalarParameterValue,
	MaterialParameterInfo,
	VectorParameterValue,
	DoubleVectorParameterValue,
	TextureParameterValue,
	TextureCollectionParameterValue,
	RuntimeVirtualTextureParameterValue,
	SparseVolumeTextureParameterValue,
	FontParameterValue,
	UserSceneTextureOverride,
	MaterialInstanceBasePropertyOverrides,
	DisplacementScaling,
	DisplacementFadeRange,
	StaticParameterSetRuntimeData,
	StaticSwitchParameter,
	MaterialLayersFunctionsRuntimeData,
	LightmassMaterialInterfaceSettings,
	MaterialTextureInfo,
	Material,
	MaterialShadingModelField,
	MaterialCachedExpressionData,
	MaterialCachedParameterEntry,
	MaterialFunctionInfo,
	MaterialParameterCollectionInfo,
	MaterialInstanceCachedData,
}

internal static class MaterialSchema
{
	internal enum Container { Single, Array, Set }
	internal readonly record struct Field( string Name, MaterialFieldType Type, Container Storage = Container.Single );
	static readonly System.Collections.Generic.Dictionary<MaterialFieldType, Field[]> Tables = new()
	{
		[MaterialFieldType.MaterialInstanceConstant] =
		[
			new( "PhysMaterial", MaterialFieldType.Object ), // 0
			new( "PhysMaterialMask", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[0]", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[1]", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[2]", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[3]", MaterialFieldType.Object ), // 5
			new( "PhysicalMaterialMap[4]", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[5]", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[6]", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[7]", MaterialFieldType.Object ),
			new( "Parent", MaterialFieldType.Object ), // 10
			new( "NaniteOverrideMaterial", MaterialFieldType.MaterialOverrideNanite ),
			new( "bHasStaticPermutationResource", MaterialFieldType.Bool ),
			new( "bOverrideSubsurfaceProfile", MaterialFieldType.Bool ),
			new( "bOverrideBlendableLocation", MaterialFieldType.Bool ),
			new( "bOverrideBlendablePriority", MaterialFieldType.Bool ), // 15
			new( "BlendableLocationOverride", MaterialFieldType.Byte ),
			new( "BlendablePriorityOverride", MaterialFieldType.Int32 ),
			new( "ScalarParameterValues", MaterialFieldType.ScalarParameterValue, Container.Array ),
			new( "VectorParameterValues", MaterialFieldType.VectorParameterValue, Container.Array ),
			new( "DoubleVectorParameterValues", MaterialFieldType.DoubleVectorParameterValue, Container.Array ), // 20
			new( "TextureParameterValues", MaterialFieldType.TextureParameterValue, Container.Array ),
			new( "TextureCollectionParameterValues", MaterialFieldType.TextureCollectionParameterValue, Container.Array ),
			new( "RuntimeVirtualTextureParameterValues", MaterialFieldType.RuntimeVirtualTextureParameterValue, Container.Array ),
			new( "SparseVolumeTextureParameterValues", MaterialFieldType.SparseVolumeTextureParameterValue, Container.Array ),
			new( "FontParameterValues", MaterialFieldType.FontParameterValue, Container.Array ), // 25
			new( "UserSceneTextureOverrides", MaterialFieldType.UserSceneTextureOverride, Container.Array ),
			new( "BasePropertyOverrides", MaterialFieldType.MaterialInstanceBasePropertyOverrides ),
			new( "StaticParametersRuntime", MaterialFieldType.StaticParameterSetRuntimeData ),
			new( "SubsurfaceProfile", MaterialFieldType.Object ),
			new( "SubsurfaceProfiles", MaterialFieldType.Object, Container.Array ), // 30
			new( "SpecularProfiles", MaterialFieldType.Object, Container.Array ),
			new( "NeuralProfile", MaterialFieldType.Object ),
			new( "LightmassSettings", MaterialFieldType.LightmassMaterialInterfaceSettings ),
			new( "TextureStreamingData", MaterialFieldType.MaterialTextureInfo, Container.Array ),
			new( "AssetUserData", MaterialFieldType.Object, Container.Array ), // 35
			new( "bIncludedInBaseGame", MaterialFieldType.Bool ),
		],
		[MaterialFieldType.MaterialOverrideNanite] =
		[
			new( "bEnableOverride", MaterialFieldType.Bool ), // 0
			new( "OverrideMaterial", MaterialFieldType.Object ),
			new( "OverrideMaterialRef", MaterialFieldType.SoftObjectPath ),
		],
		[MaterialFieldType.ScalarParameterValue] =
		[
			new( "ParameterInfo", MaterialFieldType.MaterialParameterInfo ), // 0
			new( "ParameterValue", MaterialFieldType.Float ),
			new( "ExpressionGUID", MaterialFieldType.Guid ),
		],
		[MaterialFieldType.MaterialParameterInfo] =
		[
			new( "Name", MaterialFieldType.FName ), // 0
			new( "Association", MaterialFieldType.Byte ),
			new( "Index", MaterialFieldType.Int32 ),
		],
		[MaterialFieldType.VectorParameterValue] =
		[
			new( "ParameterInfo", MaterialFieldType.MaterialParameterInfo ), // 0
			new( "ParameterValue", MaterialFieldType.LinearColor ),
			new( "ExpressionGUID", MaterialFieldType.Guid ),
		],
		[MaterialFieldType.DoubleVectorParameterValue] =
		[
			new( "ParameterInfo", MaterialFieldType.MaterialParameterInfo ), // 0
			new( "ParameterValue", MaterialFieldType.Vector4d ),
			new( "ExpressionGUID", MaterialFieldType.Guid ),
		],
		[MaterialFieldType.TextureParameterValue] =
		[
			new( "ParameterInfo", MaterialFieldType.MaterialParameterInfo ), // 0
			new( "ParameterValue", MaterialFieldType.Object ),
			new( "ExpressionGUID", MaterialFieldType.Guid ),
		],
		[MaterialFieldType.TextureCollectionParameterValue] =
		[
			new( "ParameterInfo", MaterialFieldType.MaterialParameterInfo ), // 0
			new( "ParameterValue", MaterialFieldType.Object ),
			new( "ExpressionGUID", MaterialFieldType.Guid ),
		],
		[MaterialFieldType.RuntimeVirtualTextureParameterValue] =
		[
			new( "ParameterInfo", MaterialFieldType.MaterialParameterInfo ), // 0
			new( "ParameterValue", MaterialFieldType.Object ),
			new( "ExpressionGUID", MaterialFieldType.Guid ),
		],
		[MaterialFieldType.SparseVolumeTextureParameterValue] =
		[
			new( "ParameterInfo", MaterialFieldType.MaterialParameterInfo ), // 0
			new( "ParameterValue", MaterialFieldType.Object ),
			new( "ExpressionGUID", MaterialFieldType.Guid ),
		],
		[MaterialFieldType.FontParameterValue] =
		[
			new( "ParameterInfo", MaterialFieldType.MaterialParameterInfo ), // 0
			new( "FontValue", MaterialFieldType.Object ),
			new( "FontPage", MaterialFieldType.Int32 ),
			new( "ExpressionGUID", MaterialFieldType.Guid ),
		],
		[MaterialFieldType.UserSceneTextureOverride] =
		[
			new( "Key", MaterialFieldType.FName ), // 0
			new( "Value", MaterialFieldType.FName ),
		],
		[MaterialFieldType.MaterialInstanceBasePropertyOverrides] =
		[
			new( "bOverride_OpacityMaskClipValue", MaterialFieldType.Bool ), // 0
			new( "bOverride_BlendMode", MaterialFieldType.Bool ),
			new( "bOverride_ShadingModel", MaterialFieldType.Bool ),
			new( "bOverride_DitheredLODTransition", MaterialFieldType.Bool ),
			new( "bOverride_CastDynamicShadowAsMasked", MaterialFieldType.Bool ),
			new( "bOverride_TwoSided", MaterialFieldType.Bool ), // 5
			new( "bOverride_bIsThinSurface", MaterialFieldType.Bool ),
			new( "bOverride_OutputTranslucentVelocity", MaterialFieldType.Bool ),
			new( "bOverride_bHasPixelAnimation", MaterialFieldType.Bool ),
			new( "bOverride_bEnableTessellation", MaterialFieldType.Bool ),
			new( "bOverride_DisplacementScaling", MaterialFieldType.Bool ), // 10
			new( "bOverride_bEnableDisplacementFade", MaterialFieldType.Bool ),
			new( "bOverride_DisplacementFadeRange", MaterialFieldType.Bool ),
			new( "bOverride_MaxWorldPositionOffsetDisplacement", MaterialFieldType.Bool ),
			new( "TwoSided", MaterialFieldType.Bool ),
			new( "bIsThinSurface", MaterialFieldType.Bool ), // 15
			new( "DitheredLODTransition", MaterialFieldType.Bool ),
			new( "bCastDynamicShadowAsMasked", MaterialFieldType.Bool ),
			new( "bOutputTranslucentVelocity", MaterialFieldType.Bool ),
			new( "bHasPixelAnimation", MaterialFieldType.Bool ),
			new( "bEnableTessellation", MaterialFieldType.Bool ), // 20
			new( "bEnableDisplacementFade", MaterialFieldType.Bool ),
			new( "BlendMode", MaterialFieldType.Byte ),
			new( "ShadingModel", MaterialFieldType.Byte ),
			new( "OpacityMaskClipValue", MaterialFieldType.Float ),
			new( "DisplacementScaling", MaterialFieldType.DisplacementScaling ), // 25
			new( "DisplacementFadeRange", MaterialFieldType.DisplacementFadeRange ),
			new( "MaxWorldPositionOffsetDisplacement", MaterialFieldType.Float ),
		],
		[MaterialFieldType.DisplacementScaling] =
		[
			new( "Magnitude", MaterialFieldType.Float ), // 0
			new( "Center", MaterialFieldType.Float ),
		],
		[MaterialFieldType.DisplacementFadeRange] =
		[
			new( "StartSizePixels", MaterialFieldType.Float ), // 0
			new( "EndSizePixels", MaterialFieldType.Float ),
		],
		[MaterialFieldType.StaticParameterSetRuntimeData] =
		[
			new( "StaticSwitchParameters", MaterialFieldType.StaticSwitchParameter, Container.Array ), // 0
			new( "MaterialLayers", MaterialFieldType.MaterialLayersFunctionsRuntimeData ),
			new( "bHasMaterialLayers", MaterialFieldType.Bool ),
		],
		[MaterialFieldType.StaticSwitchParameter] =
		[
			new( "Value", MaterialFieldType.Bool ), // 0
			new( "ParameterInfo", MaterialFieldType.MaterialParameterInfo ),
			new( "bOverride", MaterialFieldType.Bool ),
			new( "ExpressionGUID", MaterialFieldType.Guid ),
		],
		[MaterialFieldType.MaterialLayersFunctionsRuntimeData] =
		[
			new( "Layers", MaterialFieldType.Object, Container.Array ), // 0
			new( "Blends", MaterialFieldType.Object, Container.Array ),
			new( "Tree", MaterialFieldType.MaterialLayersFunctionsTree ),
		],
		[MaterialFieldType.LightmassMaterialInterfaceSettings] =
		[
			new( "EmissiveBoost", MaterialFieldType.Float ), // 0
			new( "DiffuseBoost", MaterialFieldType.Float ),
			new( "ExportResolutionScale", MaterialFieldType.Float ),
			new( "bCastShadowAsMasked", MaterialFieldType.Bool ),
			new( "bOverrideCastShadowAsMasked", MaterialFieldType.Bool ),
			new( "bOverrideEmissiveBoost", MaterialFieldType.Bool ), // 5
			new( "bOverrideDiffuseBoost", MaterialFieldType.Bool ),
			new( "bOverrideExportResolutionScale", MaterialFieldType.Bool ),
		],
		[MaterialFieldType.MaterialTextureInfo] =
		[
			new( "SamplingScale", MaterialFieldType.Float ), // 0
			new( "UVChannelIndex", MaterialFieldType.Int32 ),
			new( "TextureName", MaterialFieldType.FName ),
		],
		[MaterialFieldType.Material] =
		[
			new( "PhysMaterial", MaterialFieldType.Object ), // 0
			new( "PhysMaterialMask", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[0]", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[1]", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[2]", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[3]", MaterialFieldType.Object ), // 5
			new( "PhysicalMaterialMap[4]", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[5]", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[6]", MaterialFieldType.Object ),
			new( "PhysicalMaterialMap[7]", MaterialFieldType.Object ),
			new( "RenderTracePhysicalMaterialOutputs", MaterialFieldType.Object, Container.Array ), // 10
			new( "MaterialDomain", MaterialFieldType.Byte ),
			new( "BlendMode", MaterialFieldType.Byte ),
			new( "DecalBlendMode", MaterialFieldType.Byte ),
			new( "MaterialDecalResponse", MaterialFieldType.Byte ),
			new( "NaniteOverrideMaterial", MaterialFieldType.MaterialOverrideNanite ), // 15
			new( "DisplacementScaling", MaterialFieldType.DisplacementScaling ),
			new( "DisplacementFadeRange", MaterialFieldType.DisplacementFadeRange ),
			new( "ShadingModel", MaterialFieldType.Byte ),
			new( "bCastDynamicShadowAsMasked", MaterialFieldType.Bool ),
			new( "ShadingModels", MaterialFieldType.MaterialShadingModelField ), // 20
			new( "OpacityMaskClipValue", MaterialFieldType.Float ),
			new( "bEnableSeparateTranslucency", MaterialFieldType.Bool ),
			new( "bEnableResponsiveAA", MaterialFieldType.Bool ),
			new( "bScreenSpaceReflections", MaterialFieldType.Bool ),
			new( "bContactShadows", MaterialFieldType.Bool ), // 25
			new( "TwoSided", MaterialFieldType.Bool ),
			new( "bIsThinSurface", MaterialFieldType.Bool ),
			new( "DitheredLODTransition", MaterialFieldType.Bool ),
			new( "DitherOpacityMask", MaterialFieldType.Bool ),
			new( "bAllowNegativeEmissiveColor", MaterialFieldType.Bool ), // 30
			new( "bHasPixelAnimation", MaterialFieldType.Bool ),
			new( "bEnableTessellation", MaterialFieldType.Bool ),
			new( "bEnableDisplacementFade", MaterialFieldType.Bool ),
			new( "TranslucencyPass", MaterialFieldType.Byte ),
			new( "TranslucencyLightingMode", MaterialFieldType.Byte ), // 35
			new( "bAffectedByTranslucencyLighting", MaterialFieldType.Bool ),
			new( "bIgnoreLumenRadianceCache", MaterialFieldType.Bool ),
			new( "bEnableMobileSeparateTranslucency", MaterialFieldType.Bool ),
			new( "NumCustomizedUVs", MaterialFieldType.Int32 ),
			new( "TranslucencyDirectionalLightingIntensity", MaterialFieldType.Float ), // 40
			new( "TranslucentShadowDensityScale", MaterialFieldType.Float ),
			new( "TranslucentSelfShadowDensityScale", MaterialFieldType.Float ),
			new( "TranslucentSelfShadowSecondDensityScale", MaterialFieldType.Float ),
			new( "TranslucentSelfShadowSecondOpacity", MaterialFieldType.Float ),
			new( "TranslucentBackscatteringExponent", MaterialFieldType.Float ), // 45
			new( "TranslucentMultipleScatteringExtinction", MaterialFieldType.LinearColor ),
			new( "TranslucentShadowStartOffset", MaterialFieldType.Float ),
			new( "bDisableDepthTest", MaterialFieldType.Bool ),
			new( "bWriteOnlyAlpha", MaterialFieldType.Bool ),
			new( "bGenerateSphericalParticleNormals", MaterialFieldType.Bool ), // 50
			new( "bTangentSpaceNormal", MaterialFieldType.Bool ),
			new( "bUseEmissiveForDynamicAreaLighting", MaterialFieldType.Bool ),
			new( "bUsedAsSpecialEngineMaterial", MaterialFieldType.Bool ),
			new( "bUsedWithSkeletalMesh", MaterialFieldType.Bool ),
			new( "bUsedWithEditorCompositing", MaterialFieldType.Bool ), // 55
			new( "bUsedWithParticleSprites", MaterialFieldType.Bool ),
			new( "bUsedWithBeamTrails", MaterialFieldType.Bool ),
			new( "bUsedWithMeshParticles", MaterialFieldType.Bool ),
			new( "bUsedWithNiagaraSprites", MaterialFieldType.Bool ),
			new( "bUsedWithNiagaraRibbons", MaterialFieldType.Bool ), // 60
			new( "bUsedWithNiagaraMeshParticles", MaterialFieldType.Bool ),
			new( "bUsedWithGeometryCache", MaterialFieldType.Bool ),
			new( "bUsedWithStaticLighting", MaterialFieldType.Bool ),
			new( "bUsedWithMorphTargets", MaterialFieldType.Bool ),
			new( "bUsedWithSplineMeshes", MaterialFieldType.Bool ), // 65
			new( "bUsedWithInstancedStaticMeshes", MaterialFieldType.Bool ),
			new( "bUsedWithGeometryCollections", MaterialFieldType.Bool ),
			new( "bUsesDistortion", MaterialFieldType.Bool ),
			new( "bRootNodeOverridesDefaultDistortion", MaterialFieldType.Bool ),
			new( "bUsedWithClothing", MaterialFieldType.Bool ), // 70
			new( "bUsedWithWater", MaterialFieldType.Bool ),
			new( "bUsedWithHairStrands", MaterialFieldType.Bool ),
			new( "bUsedWithLidarPointCloud", MaterialFieldType.Bool ),
			new( "bUsedWithVirtualHeightfieldMesh", MaterialFieldType.Bool ),
			new( "bUsedWithNanite", MaterialFieldType.Bool ), // 75
			new( "bUsedWithVolumetricCloud", MaterialFieldType.Bool ),
			new( "bAllowSetParametersFromAnimationCurves", MaterialFieldType.Bool ),
			new( "bUsedWithHeterogeneousVolumes", MaterialFieldType.Bool ),
			new( "bUsedWithUI", MaterialFieldType.Bool ),
			new( "bForceCompatibleWithLightFunctionAtlas", MaterialFieldType.Bool ), // 80
			new( "bAutomaticallySetUsageInEditor", MaterialFieldType.Bool ),
			new( "bFullyRough", MaterialFieldType.Bool ),
			new( "bUseFullPrecision", MaterialFieldType.Bool ),
			new( "FloatPrecisionMode", MaterialFieldType.Byte ),
			new( "bUseLightmapDirectionality", MaterialFieldType.Bool ), // 85
			new( "bMobileEnableHighQualityBRDF", MaterialFieldType.Bool ),
			new( "bUseAlphaToCoverage", MaterialFieldType.Bool ),
			new( "bForwardRenderUsePreintegratedGFForSimpleIBL", MaterialFieldType.Bool ),
			new( "bUseHQForwardReflections", MaterialFieldType.Bool ),
			new( "bForwardBlendsSkyLightCubemaps", MaterialFieldType.Bool ), // 90
			new( "bUsePlanarForwardReflections", MaterialFieldType.Bool ),
			new( "bNormalCurvatureToRoughness", MaterialFieldType.Bool ),
			new( "AllowTranslucentCustomDepthWrites", MaterialFieldType.Bool ),
			new( "bAllowFrontLayerTranslucency", MaterialFieldType.Bool ),
			new( "Wireframe", MaterialFieldType.Bool ), // 95
			new( "ShadingRate", MaterialFieldType.Byte ),
			new( "bAllowVariableRateShading", MaterialFieldType.Bool ),
			new( "bCanMaskedBeAssumedOpaque", MaterialFieldType.Bool ),
			new( "bIsMasked", MaterialFieldType.Bool ),
			new( "bIsPreviewMaterial", MaterialFieldType.Bool ), // 100
			new( "bIsFunctionPreviewMaterial", MaterialFieldType.Bool ),
			new( "bUseMaterialAttributes", MaterialFieldType.Bool ),
			new( "bEnableExecWire", MaterialFieldType.Bool ),
			new( "bEnableNewHLSLGenerator", MaterialFieldType.Bool ),
			new( "bAllowDynamicIf", MaterialFieldType.Bool ), // 105
			new( "bCastRayTracedShadows", MaterialFieldType.Bool ),
			new( "bUseTranslucencyVertexFog", MaterialFieldType.Bool ),
			new( "bApplyCloudFogging", MaterialFieldType.Bool ),
			new( "bIsSky", MaterialFieldType.Bool ),
			new( "bComputeFogPerPixel", MaterialFieldType.Bool ), // 110
			new( "bOutputTranslucentVelocity", MaterialFieldType.Bool ),
			new( "bAllowDevelopmentShaderCompile", MaterialFieldType.Bool ),
			new( "bIsMaterialEditorStatsMaterial", MaterialFieldType.Bool ),
			new( "BlendableLocation", MaterialFieldType.Byte ),
			new( "BlendableOutputAlpha", MaterialFieldType.Bool ), // 115
			new( "UserSceneTexture", MaterialFieldType.FName ),
			new( "UserTextureDivisor", MaterialFieldType.IntPoint ),
			new( "ResolutionRelativeToInput", MaterialFieldType.FName ),
			new( "bDisablePreExposureScale", MaterialFieldType.Bool ),
			new( "bUsedWithNeuralNetworks", MaterialFieldType.Bool ), // 120
			new( "bEnableStencilTest", MaterialFieldType.Bool ),
			new( "StencilCompare", MaterialFieldType.Byte ),
			new( "StencilRefValue", MaterialFieldType.Byte ),
			new( "NeuralProfileId", MaterialFieldType.Int8 ),
			new( "RefractionMode", MaterialFieldType.Byte ), // 125
			new( "RefractionMethod", MaterialFieldType.Byte ),
			new( "RefractionCoverageMode", MaterialFieldType.Byte ),
			new( "PixelDepthOffsetMode", MaterialFieldType.Byte ),
			new( "BlendablePriority", MaterialFieldType.Int32 ),
			new( "bIsBlendable", MaterialFieldType.Bool ), // 130
			new( "PreshaderGap", MaterialFieldType.UInt16 ),
			new( "UsageFlagWarnings", MaterialFieldType.UInt32 ),
			new( "RefractionDepthBias", MaterialFieldType.Float ),
			new( "MaxWorldPositionOffsetDisplacement", MaterialFieldType.Float ),
			new( "bAlwaysEvaluateWorldPositionOffset", MaterialFieldType.Bool ), // 135
			new( "StateId", MaterialFieldType.Guid ),
			new( "SubsurfaceProfile", MaterialFieldType.Object ),
			new( "SubsurfaceProfiles", MaterialFieldType.Object, Container.Array ),
			new( "SpecularProfiles", MaterialFieldType.Object, Container.Array ),
			new( "NeuralProfile", MaterialFieldType.Object ), // 140
			new( "LightmassSettings", MaterialFieldType.LightmassMaterialInterfaceSettings ),
			new( "TextureStreamingData", MaterialFieldType.MaterialTextureInfo, Container.Array ),
			new( "AssetUserData", MaterialFieldType.Object, Container.Array ),
			new( "bIncludedInBaseGame", MaterialFieldType.Bool ),
		],
		[MaterialFieldType.MaterialShadingModelField] =
		[
			new( "ShadingModelField", MaterialFieldType.UInt16 ), // 0
		],
		[MaterialFieldType.MaterialCachedExpressionData] =
		[
			new( "RuntimeEntries[0]", MaterialFieldType.MaterialCachedParameterEntry ), // 0
			new( "RuntimeEntries[1]", MaterialFieldType.MaterialCachedParameterEntry ),
			new( "RuntimeEntries[2]", MaterialFieldType.MaterialCachedParameterEntry ),
			new( "RuntimeEntries[3]", MaterialFieldType.MaterialCachedParameterEntry ),
			new( "RuntimeEntries[4]", MaterialFieldType.MaterialCachedParameterEntry ),
			new( "RuntimeEntries[5]", MaterialFieldType.MaterialCachedParameterEntry ), // 5
			new( "RuntimeEntries[6]", MaterialFieldType.MaterialCachedParameterEntry ),
			new( "RuntimeEntries[7]", MaterialFieldType.MaterialCachedParameterEntry ),
			new( "RuntimeEntries[8]", MaterialFieldType.MaterialCachedParameterEntry ),
			new( "ScalarPrimitiveDataIndexValues", MaterialFieldType.Int32, Container.Array ),
			new( "VectorPrimitiveDataIndexValues", MaterialFieldType.Int32, Container.Array ), // 10
			new( "ScalarValues", MaterialFieldType.Float, Container.Array ),
			new( "StaticSwitchValues", MaterialFieldType.Bool, Container.Array ),
			new( "DynamicSwitchValues", MaterialFieldType.Bool, Container.Array ),
			new( "VectorValues", MaterialFieldType.LinearColor, Container.Array ),
			new( "DoubleVectorValues", MaterialFieldType.Vector4d, Container.Array ), // 15
			new( "TextureValues", MaterialFieldType.SoftObjectPath, Container.Array ),
			new( "TextureCollectionValues", MaterialFieldType.SoftObjectPath, Container.Array ),
			new( "FontValues", MaterialFieldType.SoftObjectPath, Container.Array ),
			new( "FontPageValues", MaterialFieldType.Int32, Container.Array ),
			new( "RuntimeVirtualTextureValues", MaterialFieldType.SoftObjectPath, Container.Array ), // 20
			new( "SparseVolumeTextureValues", MaterialFieldType.SoftObjectPath, Container.Array ),
			new( "ReferencedTextures", MaterialFieldType.Object, Container.Array ),
			new( "ReferencedTextureCollections", MaterialFieldType.Object, Container.Array ),
			new( "FunctionInfos", MaterialFieldType.MaterialFunctionInfo, Container.Array ),
			new( "FunctionInfosStateCRC", MaterialFieldType.UInt32 ), // 25
			new( "ParameterCollectionInfos", MaterialFieldType.MaterialParameterCollectionInfo, Container.Array ),
			new( "GrassTypes", MaterialFieldType.Object, Container.Array ),
			new( "MaterialLayers", MaterialFieldType.MaterialLayersFunctionsRuntimeData ),
			new( "DynamicParameterNames", MaterialFieldType.FName, Container.Array ),
			new( "QualityLevelsUsed", MaterialFieldType.Bool, Container.Array ), // 30
			new( "bHasMaterialLayers", MaterialFieldType.Bool ),
			new( "bHasRuntimeVirtualTextureOutput", MaterialFieldType.Bool ),
			new( "bHasFirstPersonOutput", MaterialFieldType.Bool ),
			new( "bHasSceneColor", MaterialFieldType.Bool ),
			new( "bHasPerInstanceCustomData", MaterialFieldType.Bool ), // 35
			new( "bHasWorldToParentTransform", MaterialFieldType.Bool ),
			new( "bUseParentPosition", MaterialFieldType.Bool ),
			new( "bHasPerInstanceRandom", MaterialFieldType.Bool ),
			new( "bHasVertexInterpolator", MaterialFieldType.Bool ),
			new( "bHasCustomizedUVs", MaterialFieldType.Bool ), // 40
			new( "bHasMeshPaintTexture", MaterialFieldType.Bool ),
			new( "PropertyConnectedBitmask", MaterialFieldType.UInt32 ),
			new( "PropertyConnectedMask", MaterialFieldType.UInt64 ),
		],
		[MaterialFieldType.MaterialCachedParameterEntry] =
		[
			new( "ParameterInfoSet", MaterialFieldType.MaterialParameterInfo, Container.Set ), // 0
		],
		[MaterialFieldType.MaterialFunctionInfo] =
		[
			new( "StateId", MaterialFieldType.Guid ), // 0
			new( "Function", MaterialFieldType.Object ),
		],
		[MaterialFieldType.MaterialParameterCollectionInfo] =
		[
			new( "StateId", MaterialFieldType.Guid ), // 0
			new( "ParameterCollection", MaterialFieldType.Object ),
		],
		[MaterialFieldType.MaterialInstanceCachedData] =
		[
			new( "ParentLayerIndexRemap", MaterialFieldType.Int32, Container.Array ), // 0
		],
	};

	internal static Field[] Slots( MaterialFieldType type ) => Tables[type];
}
